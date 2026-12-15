using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.ApplicationInsights;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AdventureWorks.Telemetry;

/// <summary>
/// Records which SQL server principal served this workload's connections on each trace.
/// The principal is read from the application connection itself (SUSER_SNAME/SUSER_SID) when
/// SQL is already being used. Only hashes and categorical comparisons with the configured
/// managed-identity client ID are exported.
/// This file is compiled into both api-mcp and api-functions.
/// </summary>
public sealed class SqlPrincipalTelemetry : IHostedService, IObserver<DiagnosticListener>, IDisposable
{
    public const string EventName = "Sql.SessionPrincipal";
    private const string ListenerName = "SqlClientDiagnosticListener";
    private const string OpenAfterEvent = "Microsoft.Data.SqlClient.WriteConnectionOpenAfter";
    private const string CloseBeforeEvent = "Microsoft.Data.SqlClient.WriteConnectionCloseBefore";
    private const int MaxTrackedKeys = 10_000;
    private static readonly AsyncLocal<string?> CurrentScope = new();

    private readonly TelemetryClient _telemetry;
    private readonly ILogger _logger;
    private readonly string _service;
    private readonly string? _connectionString;
    private readonly SqlConnectionStringBuilder? _target;
    private readonly Guid? _expectedClientId;
    private readonly string _expectedClientHash;
    private readonly ConcurrentDictionary<string, byte> _seen = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _subscriptions = new();
    private readonly object _verificationLock = new();
    private IDisposable? _allListeners;
    private volatile PrincipalState? _state;

    public SqlPrincipalTelemetry(TelemetryClient telemetry, ILogger<SqlPrincipalTelemetry> logger,
        string service, string? connectionString, string? expectedClientId)
    {
        _telemetry = telemetry;
        _logger = logger;
        _service = service;
        _connectionString = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString;
        _target = _connectionString is null ? null : new SqlConnectionStringBuilder(_connectionString);
        _expectedClientId = Guid.TryParse(expectedClientId, out var parsed) ? parsed : null;
        _expectedClientHash = _expectedClientId is { } id ? Hash(id) : "unconfigured";
    }

    public sealed record PrincipalState(string Match, string ServerPrincipalHash, string Source, DateTimeOffset VerifiedAt);

    /// <summary>Labels SQL connections opened in the current async flow (for example an MCP tool or function).</summary>
    public static IDisposable EnterScope(string scope)
    {
        var previous = CurrentScope.Value;
        CurrentScope.Value = scope;
        return new ScopeReset(previous);
    }

    public static string Hash(Guid clientId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientId.ToString("D")))).ToLowerInvariant();

    /// <summary>
    /// Derives the Entra application (client) ID from the SQL login. Entra service principals report
    /// "clientId@tenantId" and contained users created FROM EXTERNAL PROVIDER carry the client ID as SID.
    /// </summary>
    public static PrincipalState Classify(string? loginName, byte[]? sid, Guid? expectedClientId, DateTimeOffset verifiedAt)
    {
        Guid? observed = null;
        var source = "none";
        if (!string.IsNullOrWhiteSpace(loginName))
        {
            var separator = loginName.IndexOf('@');
            var prefix = separator > 0 ? loginName[..separator] : loginName;
            if (Guid.TryParse(prefix, out var fromName))
            {
                observed = fromName;
                source = "login-name";
            }
        }
        if (observed is null && sid is { Length: 16 })
        {
            observed = new Guid(sid);
            source = "sid";
        }
        if (observed is null)
            return new PrincipalState("unverified", "unknown", source, verifiedAt);
        var match = expectedClientId is null ? "unconfigured" : observed == expectedClientId ? "match" : "mismatch";
        return new PrincipalState(match, Hash(observed.Value), source, verifiedAt);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_connectionString is null)
        {
            _logger.LogWarning("SQL principal telemetry is disabled because no SQL connection string is configured");
            return Task.CompletedTask;
        }
        _allListeners = DiagnosticListener.AllListeners.Subscribe(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        if (listener.Name != ListenerName)
            return;
        lock (_subscriptions)
            _subscriptions.Add(listener.Subscribe(new OpenObserver(this),
                name => name is OpenAfterEvent or CloseBeforeEvent));
    }

    void IObserver<DiagnosticListener>.OnCompleted() { }
    void IObserver<DiagnosticListener>.OnError(Exception error) { }

    internal void OnConnectionOpened(object? payload)
    {
        if (payload?.GetType().GetProperty("Connection")?.GetValue(payload) is not SqlConnection connection)
            return;
        // Never query here: after an async open the caller's continuation can already be issuing
        // its own command on this connection, which races ("already an open DataReader").
        var state = _state;
        var activity = Activity.Current;
        if (activity is null || activity.TraceId == default)
            return;
        var scope = CurrentScope.Value ?? "none";
        if (_seen.Count >= MaxTrackedKeys)
            _seen.Clear();
        if (!_seen.TryAdd(activity.TraceId.ToHexString() + "|" + scope, 0))
            return;
        _telemetry.TrackEvent(EventName, new Dictionary<string, string>
        {
            ["Service"] = _service,
            ["Scope"] = scope,
            ["PrincipalMatch"] = state?.Match ?? "pending",
            ["ServerPrincipalHash"] = state?.ServerPrincipalHash ?? "unknown",
            ["PrincipalSource"] = state?.Source ?? "none",
            ["ExpectedClientHash"] = _expectedClientHash,
            ["ConnectionMatchesProbe"] = TargetMatches(connection.ConnectionString) ? "true" : "false",
            ["VerifiedAgeSeconds"] = state is null ? "-1" :
                ((long)Math.Max(0, (DateTimeOffset.UtcNow - state.VerifiedAt).TotalSeconds)).ToString(),
        });
    }

    /// <summary>
    /// Verifies the principal once, on the application's connection just before it closes. Close runs
    /// synchronously on the owning flow after its commands finish, so the probe cannot interleave with them.
    /// </summary>
    internal void OnConnectionClosing(object? payload)
    {
        if (_state is not null ||
            payload?.GetType().GetProperty("Connection")?.GetValue(payload) is not SqlConnection connection ||
            connection.State != System.Data.ConnectionState.Open)
            return;
        VerifyPrincipal(connection);
    }

    private PrincipalState? VerifyPrincipal(SqlConnection connection)
    {
        lock (_verificationLock)
        {
            if (_state is not null)
                return _state;

            var verifiedAt = DateTimeOffset.UtcNow;
            if (!TargetMatches(connection.ConnectionString))
            {
                var mismatch = new PrincipalState("mismatch", "unknown", "connection-string", verifiedAt);
                _state = mismatch;
                _logger.LogWarning("SQL session principal comparison for {Service} is {Match}", _service, mismatch.Match);
                return mismatch;
            }

            try
            {
                using var command = new SqlCommand("SELECT SUSER_SNAME(), SUSER_SID()", connection)
                {
                    CommandTimeout = 5,
                };
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                    throw new InvalidOperationException("SQL returned no principal row");
                var name = reader.IsDBNull(0) ? null : reader.GetString(0);
                var sid = reader.IsDBNull(1) ? null : (byte[])reader.GetValue(1);
                var state = Classify(name, sid, _expectedClientId, verifiedAt);
                _state = state;
                if (state.Match != "match")
                    _logger.LogWarning("SQL session principal comparison for {Service} is {Match}", _service, state.Match);
                return state;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("SQL principal verification for {Service} failed: {Error}", _service, ex.GetType().Name);
                return null;
            }
        }
    }

    internal bool TargetMatches(string? connectionString)
    {
        if (_target is null || string.IsNullOrWhiteSpace(connectionString))
            return false;
        try
        {
            var opened = new SqlConnectionStringBuilder(connectionString);
            return string.Equals(opened.DataSource, _target.DataSource, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(opened.InitialCatalog, _target.InitialCatalog, StringComparison.OrdinalIgnoreCase) &&
                   opened.Authentication == _target.Authentication &&
                   string.Equals(opened.UserID, _target.UserID, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _allListeners?.Dispose();
        lock (_subscriptions)
        {
            foreach (var subscription in _subscriptions)
                subscription.Dispose();
            _subscriptions.Clear();
        }
    }

    private sealed class OpenObserver(SqlPrincipalTelemetry owner) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(KeyValuePair<string, object?> value)
        {
            try
            {
                if (value.Key == OpenAfterEvent)
                    owner.OnConnectionOpened(value.Value);
                else if (value.Key == CloseBeforeEvent)
                    owner.OnConnectionClosing(value.Value);
            }
            catch (Exception ex) { owner._logger.LogDebug("SQL principal event skipped: {Error}", ex.GetType().Name); }
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private sealed class ScopeReset(string? previous) : IDisposable
    {
        public void Dispose() => CurrentScope.Value = previous;
    }
}
