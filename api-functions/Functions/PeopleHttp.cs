using System.Globalization;
using System.Net;
using System.Text.Json;
using ApiFunctions.Auth;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace api_functions.Functions;

/// <summary>Shared request/response helpers for the People (HR) function classes.</summary>
internal static class PeopleHttp
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static string Actor(FunctionContext context)
    {
        var user = FunctionUser.Current(context);
        return string.IsNullOrWhiteSpace(user.DisplayName) ? FinanceFunctions.ActorFor(user) : user.DisplayName!;
    }

    public static bool HasScope(FunctionContext context, string scope) => FunctionUser.Current(context).HasScope(scope);

    public static async Task<(T? Body, string? Error)> ReadAsync<T>(HttpRequestData req) where T : class
    {
        try
        {
            var body = await JsonSerializer.DeserializeAsync<T>(req.Body, Json);
            return body == null ? (null, "Request body is required.") : (body, null);
        }
        catch (JsonException)
        {
            return (null, "Request body must be JSON.");
        }
    }

    public static int? Int(string? value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;

    public static long? Long(string? value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;

    public static bool? Bool(string? value) => bool.TryParse(value, out var b) ? b : null;

    public static DateTime? Date(string? value) => PeopleFormat.ParseDate(value);

    /// <summary>Parses an optional query value; returns false when present but invalid.</summary>
    public static bool TryOptional<T>(string? raw, Func<string?, T?> parse, out T? value) where T : struct
    {
        value = string.IsNullOrWhiteSpace(raw) ? null : parse(raw);
        return string.IsNullOrWhiteSpace(raw) || value != null;
    }

    public static Task<HttpResponseData> ErrorAsync(HttpRequestData req, string message) =>
        WriteAsync(req, HttpStatusCode.BadRequest, new { error = message });

    public static Task<HttpResponseData> NotFoundAsync(HttpRequestData req, string message) =>
        WriteAsync(req, HttpStatusCode.NotFound, new { error = message });

    public static Task<HttpResponseData> ValidationAsync(HttpRequestData req, PeopleValidationException ex) =>
        ex.NotFound
            ? WriteAsync(req, HttpStatusCode.NotFound, new { error = ex.Message })
            : WriteAsync(req, ex.Conflict ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest,
                ex.Reasons.Count > 0 ? new { error = ex.Message, reasons = ex.Reasons } : new { error = ex.Message });

    public static async Task<HttpResponseData> WriteAsync(HttpRequestData req, HttpStatusCode status, object? body)
    {
        var resp = req.CreateResponse(status);
        resp.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await resp.WriteStringAsync(JsonSerializer.Serialize(body, Json));
        return resp;
    }

    /// <summary>Runs a People write, mapping validation failures to 400/404/409.</summary>
    public static async Task<HttpResponseData> WriteGuardedAsync(HttpRequestData req, Func<Task<object?>> action,
        HttpStatusCode success = HttpStatusCode.OK)
    {
        try
        {
            return await WriteAsync(req, success, await action());
        }
        catch (PeopleValidationException ex)
        {
            return await ValidationAsync(req, ex);
        }
    }
}
