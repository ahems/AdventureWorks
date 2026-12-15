import React, { useState } from "react";
import { Link, useLocation, useSearchParams } from "react-router-dom";
import { Loader2, Eye, EyeOff, Shield, Check } from "lucide-react";
import AdminLogo from "@/components/AdminLogo";
import { useAuth } from "@/context/AuthContext";
import { DEMO_PERSONAS, personaAvatarClass, personaForRole } from "@/lib/personas";
import { cn } from "@/lib/utils";
import { z } from "zod";

const loginSchema = z.object({
  email: z.string().email({ message: "Please enter a valid email" }),
  password: z.string().min(1, { message: "Password is required" }),
});

const initials = (name: string) =>
  name
    .split(" ")
    .map((part) => part[0])
    .join("")
    .slice(0, 2);

const LoginPage: React.FC = () => {
  const [showPassword, setShowPassword] = useState(false);
  const [errors, setErrors] = useState<Record<string, string>>({});

  const location = useLocation();
  const [searchParams] = useSearchParams();
  const preselected = personaForRole(searchParams.get("persona"));
  const [email, setEmail] = useState(preselected?.email ?? "");
  const [password, setPassword] = useState(preselected?.password ?? "");
  const selected = DEMO_PERSONAS.find((p) => p.email === email && p.password === password);

  const { login, isLoading } = useAuth();
  const authError = (location.state as { authError?: string } | null)?.authError;

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setErrors({});

    const result = loginSchema.safeParse({ email, password });
    if (!result.success) {
      const fieldErrors: Record<string, string> = {};
      result.error.errors.forEach((err) => {
        if (err.path[0]) {
          fieldErrors[err.path[0] as string] = err.message;
        }
      });
      setErrors(fieldErrors);
      return;
    }

    // On success the browser is redirected through the api-mcp authorization
    // server to obtain the data-access token and returns via /oauth/callback.
    // login() only accepts same-origin relative paths for returnTo.
    const returnTo =
      searchParams.get("returnTo") ?? (location.state as { returnTo?: unknown } | null)?.returnTo;
    await login(email, password, typeof returnTo === "string" ? returnTo : "/");
  };

  return (
    <div className="min-h-screen bg-doodle-bg flex flex-col">
      {/* Header */}
      <header className="border-b-4 border-doodle-text">
        <div className="container mx-auto px-4">
          <div className="flex items-center justify-between h-16">
            <Link to="/" className="flex items-center gap-2 group">
              <div className="group-hover:rotate-6 transition-transform">
                <AdminLogo className="w-8 h-8" />
              </div>
              <div className="flex flex-col">
                <span className="font-doodle text-xl font-bold text-doodle-text leading-tight">
                  Adventure<span className="text-doodle-accent">Works</span>
                </span>
                <span className="font-doodle text-xs text-doodle-text/60 -mt-1">
                  Business Management Portal
                </span>
              </div>
            </Link>
          </div>
        </div>
      </header>

      {/* Main Content */}
      <main className="flex-1 flex items-center justify-center p-4">
        <div className="w-full max-w-md sm:max-w-lg">
          {/* Auth Card */}
          <div className="doodle-card p-6 md:p-8">
            <div className="text-center mb-6">
              <div className="inline-flex items-center justify-center w-16 h-16 bg-doodle-green/20 border-2 border-doodle-text mb-4">
                <Shield className="w-8 h-8 text-doodle-green" />
              </div>
              <h1 className="font-doodle text-2xl md:text-3xl font-bold text-doodle-text">
                Employee Login
              </h1>
              <p className="font-doodle text-doodle-text/70 mt-2">
                Sign in with your corporate credentials
              </p>
            </div>

            {authError && (
              <div
                role="alert"
                className="mb-4 border-2 border-doodle-accent bg-doodle-accent/10 p-3 font-doodle text-sm text-doodle-text"
              >
                {authError}
              </div>
            )}

            <form onSubmit={handleSubmit} className="space-y-4">
              {/* Email */}
              <div>
                <label
                  htmlFor="email"
                  className="font-doodle text-sm text-doodle-text block mb-1"
                >
                  Email Address
                </label>
                <input
                  id="email"
                  type="email"
                  value={email}
                  onChange={(e) => setEmail(e.target.value)}
                  className={`doodle-input w-full ${errors.email ? "border-doodle-accent" : ""}`}
                  placeholder="you@adventureworks.com"
                />
                {errors.email && (
                  <p className="font-doodle text-xs text-doodle-accent mt-1">
                    {errors.email}
                  </p>
                )}
              </div>

              {/* Password */}
              <div>
                <label
                  htmlFor="password"
                  className="font-doodle text-sm text-doodle-text block mb-1"
                >
                  Password
                </label>
                <div className="relative">
                  <input
                    id="password"
                    type={showPassword ? "text" : "password"}
                    value={password}
                    onChange={(e) => setPassword(e.target.value)}
                    className={`doodle-input w-full pr-10 ${errors.password ? "border-doodle-accent" : ""}`}
                    placeholder="••••••••"
                  />
                  <button
                    type="button"
                    onClick={() => setShowPassword(!showPassword)}
                    className="absolute right-3 top-1/2 -translate-y-1/2 text-doodle-text/50 hover:text-doodle-text"
                  >
                    {showPassword ? (
                      <EyeOff className="w-5 h-5" />
                    ) : (
                      <Eye className="w-5 h-5" />
                    )}
                  </button>
                </div>
                {errors.password && (
                  <p className="font-doodle text-xs text-doodle-accent mt-1">
                    {errors.password}
                  </p>
                )}
              </div>

              {/* Submit Button */}
              <button
                type="submit"
                disabled={isLoading}
                className="doodle-button doodle-button-primary w-full py-3 text-lg flex items-center justify-center gap-2"
              >
                {isLoading ? (
                  <>
                    <Loader2 className="w-5 h-5 animate-spin" />
                    Signing in...
                  </>
                ) : (
                  "Sign In"
                )}
              </button>
            </form>

            {/* Demo personas: pick one to fill the form, then Sign In. */}
            <div className="mt-6 pt-4 border-t-2 border-dashed border-doodle-text/20">
              <p className="font-doodle text-sm text-doodle-text/70 mb-3 text-center">
                Sign in as a demo employee
              </p>
              <div
                role="radiogroup"
                aria-label="Demo employees"
                className="grid grid-cols-2 sm:grid-cols-3 gap-2"
              >
                {DEMO_PERSONAS.map((persona) => {
                  const isSelected = selected?.email === persona.email;
                  return (
                    <button
                      key={persona.email}
                      type="button"
                      role="radio"
                      aria-checked={isSelected}
                      data-testid={`persona-${persona.role}`}
                      onClick={() => {
                        setEmail(persona.email);
                        setPassword(persona.password);
                        setErrors({});
                      }}
                      title={`${persona.name}, ${persona.jobTitle}`}
                      className={cn(
                        "relative flex items-center gap-2 p-2 border-2 rounded-md text-left font-doodle transition-colors",
                        isSelected
                          ? "border-doodle-text bg-doodle-green/15"
                          : "border-doodle-text/20 hover:border-doodle-text/60 bg-doodle-text/5",
                      )}
                    >
                      <span
                        className={cn(
                          "w-8 h-8 shrink-0 rounded-full flex items-center justify-center text-white text-xs font-bold",
                          personaAvatarClass(persona.role),
                        )}
                        aria-hidden="true"
                      >
                        {initials(persona.name)}
                      </span>
                      <span className="flex flex-col min-w-0 leading-tight">
                        <span className="text-sm font-semibold truncate">{persona.firstName}</span>
                        <span className="text-[11px] text-doodle-text/60 truncate">{persona.roleLabel}</span>
                      </span>
                      {isSelected && (
                        <Check className="absolute top-1 right-1 w-3.5 h-3.5 text-doodle-green" aria-hidden="true" />
                      )}
                    </button>
                  );
                })}
              </div>
              <div className="mt-3 min-h-[3.5rem] font-doodle text-xs text-doodle-text/70 text-center" aria-live="polite">
                {selected ? (
                  <>
                    <p className="font-semibold text-doodle-text">
                      {selected.name} · {selected.jobTitle}
                    </p>
                    <p>{selected.summary}</p>
                    <p className="text-doodle-text/50">
                      {selected.email} · {selected.password}
                    </p>
                  </>
                ) : (
                  <p className="pt-3">Each employee sees only the features their role allows.</p>
                )}
              </div>
            </div>

            {/* Help Text */}
            <p className="font-doodle text-xs text-center text-doodle-text/50 mt-4">
              Forgot your password? Contact IT support.
            </p>
          </div>
        </div>
      </main>
    </div>
  );
};

export default LoginPage;
