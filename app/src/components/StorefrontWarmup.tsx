import { useEffect, useRef, useState, type ReactNode } from "react";
import { useLocation } from "react-router-dom";
import { useTranslation } from "react-i18next";
import {
  Bike, Check, ExternalLink, Factory, LayoutDashboard, Leaf, LoaderCircle, Mountain, ShieldCheck, Wind, Wrench,
} from "lucide-react";
import { Button } from "@/components/ui/button";
import { initialHealthChecks, type HealthCheck } from "@/lib/healthChecks";
import { getAdminAppUrl, getFunctionsApiUrl, getGraphQLApiUrl, getManufacturingAppUrl } from "@/lib/utils";
import { reportHandledFailure } from "@/lib/appInsights";
import { demoSiteUrl, warmUpStorefront } from "@/lib/storefrontWarmup";

const pitStops = [
  { key: "tires", Icon: Wind },
  { key: "gears", Icon: Wrench },
  { key: "trail", Icon: Mountain },
  { key: "helmets", Icon: ShieldCheck },
  { key: "bikes", Icon: Bike },
  { key: "footprint", Icon: Leaf },
] as const;

const services = [
  { key: "catalog", ids: ["graphql", "sql"] },
  { key: "signIn", ids: ["mcp", "mcp-ready", "oauth"] },
  { key: "services", ids: ["functions", "blobs", "queues", "tables"] },
] as const;

export default function StorefrontWarmup({ children }: { children: ReactNode }) {
  const { t } = useTranslation("common");
  const { pathname } = useLocation();
  const diagnostics = pathname.replace(/\/+$/, "") === "/health";
  const [state, setState] = useState<"warming" | "ready" | "failed">("warming");
  const [attempt, setAttempt] = useState(0);
  const [checks, setChecks] = useState<HealthCheck[]>(initialHealthChecks);
  const [pitStop, setPitStop] = useState(0);
  const screen = useRef<HTMLElement>(null);

  useEffect(() => {
    if (diagnostics || state !== "warming") return;
    const controller = new AbortController();
    screen.current?.focus();
    void warmUpStorefront({
      graphqlUrl: getGraphQLApiUrl(),
      functionsUrl: getFunctionsApiUrl(),
    }, controller.signal, setChecks).then(() => {
      if (!controller.signal.aborted) setState("ready");
    }).catch((error: unknown) => {
      if (controller.signal.aborted) return;
      reportHandledFailure(error, "storefront-warmup");
      setState("failed");
    });
    return () => controller.abort();
  }, [attempt, diagnostics, state]);

  useEffect(() => {
    if (diagnostics || state !== "warming") return;
    const timer = setTimeout(() => setPitStop(index => (index + 1) % pitStops.length), 4_500);
    return () => clearTimeout(timer);
  }, [diagnostics, state, pitStop]);

  if (diagnostics || state === "ready") return children;

  const failed = state === "failed";
  const { Icon, key } = pitStops[pitStop];
  const demoSites = [
    { key: "admin", href: demoSiteUrl(getAdminAppUrl()), SiteIcon: LayoutDashboard },
    { key: "manufacturing", href: demoSiteUrl(getManufacturingAppUrl()), SiteIcon: Factory },
  ].filter((site): site is typeof site & { href: string } => site.href !== null);

  return (
    <main ref={screen} tabIndex={-1} aria-labelledby="warmup-title"
      className="flex min-h-screen items-center justify-center bg-background px-5 py-10 outline-none">
      <section className="w-full max-w-2xl text-center">
        <p className="mb-8 text-sm font-bold uppercase tracking-widest text-accent">
          AdventureWorks / {t("warmup.badge")}
        </p>
        <div className="doodle-border mx-auto mb-8 flex h-28 w-28 -rotate-3 items-center justify-center bg-secondary"
          aria-hidden="true">
          <Bike className="h-16 w-16 text-primary motion-safe:animate-pulse" strokeWidth={1.5} />
        </div>
        <h1 id="warmup-title" className="text-3xl font-bold leading-tight sm:text-4xl">
          {t(failed ? "warmup.failedTitle" : "warmup.title")}
        </h1>
        <p className="mx-auto mt-5 max-w-xl text-sm leading-relaxed text-muted-foreground sm:text-base">
          {t("warmup.description")}
        </p>
        <div role="status" className="mt-4 text-sm">
          {t(failed ? "warmup.failedDescription" : "warmup.wait")}
        </div>

        {!failed && (
          <div className="doodle-border-light my-8 flex min-h-24 items-center justify-center gap-4 bg-secondary p-5"
            aria-hidden="true">
            <Icon key={key} className="h-8 w-8 shrink-0 text-accent motion-safe:animate-bounce" />
            <p className="text-lg font-bold">{t(`warmup.pitStops.${key}`)}</p>
          </div>
        )}

        <ul className="my-8 grid gap-3 text-sm sm:grid-cols-3">
          {services.map(service => {
            const ready = service.ids.every(id => checks.some(check => check.id === id && check.status === "healthy"));
            const StatusIcon = ready ? Check : failed ? Wrench : LoaderCircle;
            return (
              <li key={service.key} className="rounded border bg-card p-4">
                <StatusIcon aria-hidden="true"
                  className={`mx-auto mb-3 h-5 w-5 ${ready ? "text-accent" : "text-muted-foreground"} ${!ready && !failed ? "motion-safe:animate-spin" : ""}`} />
                <span className="block font-bold">{t(`warmup.${service.key}`)}</span>
                <span className="mt-1 block text-muted-foreground">
                  {t(ready ? "warmup.ready" : failed ? "warmup.unavailable" : "warmup.starting")}
                </span>
              </li>
            );
          })}
        </ul>

        {failed && (
          <div className="flex flex-wrap items-center justify-center gap-5">
            <Button onClick={() => {
              setState("warming");
              setAttempt(value => value + 1);
            }}>{t("warmup.retry")}</Button>
            <a href="/health" className="text-sm underline underline-offset-4">{t("warmup.diagnostics")}</a>
          </div>
        )}

        {demoSites.length > 0 && (
          <nav aria-labelledby="warmup-demo-sites" className="mt-10 border-t pt-8">
            <h2 id="warmup-demo-sites" className="mb-4 text-sm font-bold">{t("warmup.demoSites.title")}</h2>
            <ul className="grid gap-3 text-left text-sm sm:grid-cols-2">
              {demoSites.map(({ key: site, href, SiteIcon }) => (
                <li key={site}>
                  <a href={href} target="_blank" rel="noopener noreferrer"
                    className="flex h-full items-center gap-3 rounded border bg-card p-4 transition-colors hover:border-primary focus-visible:outline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary">
                    <SiteIcon aria-hidden="true" className="h-6 w-6 shrink-0 text-accent" />
                    <span className="min-w-0 flex-1">
                      <span className="block font-bold">{t(`warmup.demoSites.${site}`)}</span>
                      <span className="block text-muted-foreground">{t(`warmup.demoSites.${site}Description`)}</span>
                      <span className="sr-only">{t("warmup.demoSites.newTab")}</span>
                    </span>
                    <ExternalLink aria-hidden="true" className="h-4 w-4 shrink-0 text-muted-foreground" />
                  </a>
                </li>
              ))}
            </ul>
          </nav>
        )}
        <p className="mt-8 flex items-center justify-center gap-2 text-xs leading-relaxed text-muted-foreground">
          <Leaf aria-hidden="true" className="h-4 w-4 shrink-0" />
          {t("warmup.footnote")}
        </p>
      </section>
    </main>
  );
}
