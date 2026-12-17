import { useEffect, useRef, useState, type ReactNode } from "react";
import { useLocation } from "react-router-dom";
import { useTranslation } from "react-i18next";
import {
  Activity, BadgePercent, BarChart3, Bike, BookOpen, Bot, Check, ChevronLeft, ChevronRight, ClipboardCheck,
  ExternalLink, Factory, FileText, Gauge, Globe, Hammer, HardHat, Handshake, ImagePlus, Landmark,
  Languages, LayoutDashboard, Leaf, LineChart, LoaderCircle, Mail, MessageCircle, MessageSquareText, Mountain,
  Network, PackageCheck, Pause, Play, Plug, Radar, Radio, Scale, Search, ShieldCheck, ShoppingBag, ShoppingCart,
  SlidersHorizontal, Sparkles, Star, Tag, TrendingDown, Truck, UserPlus, Users, Wand2, Warehouse, Wind, Wrench,
  type LucideIcon,
} from "lucide-react";
import { Button } from "@/components/ui/button";
import { initialHealthChecks, type HealthCheck } from "@/lib/healthChecks";
import { getAdminAppUrl, getFunctionsApiUrl, getGraphQLApiUrl, getManufacturingAppUrl } from "@/lib/utils";
import { reportHandledFailure } from "@/lib/appInsights";
import { demoSiteUrl, shuffle, warmUpStorefront } from "@/lib/storefrontWarmup";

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

type DemoApp = "shop" | "admin" | "manufacturing";

// Feature tips: copy lives in warmup.tips.items.<key>; admin/manufacturing tips show only when that app is linked.
const tips: readonly { key: string; app: DemoApp; Icon: LucideIcon }[] = [
  { key: "randomUser", app: "shop", Icon: Users },
  { key: "localShopper", app: "shop", Icon: Globe },
  { key: "languages", app: "shop", Icon: Languages },
  { key: "aiSearch", app: "shop", Icon: Search },
  { key: "helpMeChoose", app: "shop", Icon: Wand2 },
  { key: "chat", app: "shop", Icon: MessageCircle },
  { key: "safety", app: "shop", Icon: ShieldCheck },
  { key: "checkout", app: "shop", Icon: ShoppingCart },
  { key: "tracking", app: "shop", Icon: Truck },
  { key: "receipt", app: "shop", Icon: FileText },
  { key: "compare", app: "shop", Icon: Scale },
  { key: "sale", app: "shop", Icon: Tag },
  { key: "reviews", app: "shop", Icon: Star },
  { key: "browse", app: "shop", Icon: SlidersHorizontal },
  { key: "signUp", app: "shop", Icon: UserPlus },
  { key: "health", app: "shop", Icon: Activity },
  { key: "adminChat", app: "admin", Icon: Bot },
  { key: "liveOrders", app: "admin", Icon: Radio },
  { key: "shipOrder", app: "admin", Icon: PackageCheck },
  { key: "shoppingSimulator", app: "admin", Icon: ShoppingBag },
  { key: "generateProducts", app: "admin", Icon: Sparkles },
  { key: "productMakeover", app: "admin", Icon: ImagePlus },
  { key: "reviewModeration", app: "admin", Icon: MessageSquareText },
  { key: "promotions", app: "admin", Icon: BadgePercent },
  { key: "reports", app: "admin", Icon: BarChart3 },
  { key: "lossMakers", app: "admin", Icon: TrendingDown },
  { key: "staleCarts", app: "admin", Icon: ShoppingCart },
  { key: "customerEmails", app: "admin", Icon: Mail },
  { key: "aiQuality", app: "admin", Icon: Gauge },
  { key: "mcpInspector", app: "admin", Icon: Plug },
  { key: "productionHub", app: "manufacturing", Icon: Factory },
  { key: "manufacturingAgent", app: "manufacturing", Icon: Bot },
  { key: "shopFloor", app: "manufacturing", Icon: HardHat },
  { key: "build", app: "manufacturing", Icon: Hammer },
  { key: "instructions", app: "manufacturing", Icon: BookOpen },
  { key: "bom", app: "manufacturing", Icon: Network },
  { key: "suppliers", app: "manufacturing", Icon: Handshake },
  { key: "planning", app: "manufacturing", Icon: LineChart },
  { key: "finance", app: "manufacturing", Icon: Landmark },
  { key: "warehouse", app: "manufacturing", Icon: Warehouse },
  { key: "tracker", app: "manufacturing", Icon: Radar },
  { key: "approvals", app: "manufacturing", Icon: ClipboardCheck },
];

export default function StorefrontWarmup({ children }: { children: ReactNode }) {
  const { t } = useTranslation("common");
  const { pathname } = useLocation();
  const diagnostics = pathname.replace(/\/+$/, "") === "/health";
  const [state, setState] = useState<"warming" | "ready" | "failed">("warming");
  const [attempt, setAttempt] = useState(0);
  const [checks, setChecks] = useState<HealthCheck[]>(initialHealthChecks);
  const [pitStop, setPitStop] = useState(0);
  const [tipOrder] = useState(() => shuffle(tips));
  const [tipIndex, setTipIndex] = useState(0);
  const [tipsPaused, setTipsPaused] = useState(false);
  const screen = useRef<HTMLElement>(null);

  const siteUrls: Record<DemoApp, string | null> = {
    shop: null,
    admin: demoSiteUrl(getAdminAppUrl()),
    manufacturing: demoSiteUrl(getManufacturingAppUrl()),
  };
  const visibleTips = tipOrder.filter(tip => tip.app === "shop" || siteUrls[tip.app] !== null);
  const tipCount = visibleTips.length;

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

  useEffect(() => {
    if (diagnostics || state === "ready" || tipsPaused || tipCount < 2) return;
    const timer = setTimeout(() => setTipIndex(index => (index + 1) % tipCount), 9_000);
    return () => clearTimeout(timer);
  }, [diagnostics, state, tipIndex, tipsPaused, tipCount]);

  if (diagnostics || state === "ready") return children;

  const failed = state === "failed";
  const { Icon, key } = pitStops[pitStop];
  const demoSites = [
    { key: "admin", href: siteUrls.admin, SiteIcon: LayoutDashboard },
    { key: "manufacturing", href: siteUrls.manufacturing, SiteIcon: Factory },
  ].filter((site): site is typeof site & { href: string } => site.href !== null);
  const tip = tipCount > 0 ? visibleTips[tipIndex % tipCount] : null;
  const tipSite = tip && tip.app !== "shop" ? siteUrls[tip.app] : null;
  const appName = (app: DemoApp) => t(app === "shop" ? "warmup.tips.shop" : `warmup.demoSites.${app}`);
  const showTip = (step: number) => setTipIndex(index => (index + step + tipCount) % tipCount);

  return (
    <main ref={screen} tabIndex={-1} aria-labelledby="warmup-title"
      className="flex min-h-screen items-center justify-center bg-background px-5 py-10 outline-none">
      <div className="grid w-full max-w-6xl items-start gap-10 lg:grid-cols-[minmax(0,1fr)_22rem]">
        <section className="mx-auto w-full max-w-2xl text-center">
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

        {tip && (
          <aside aria-labelledby="warmup-tips-title" className="doodle-border-light bg-card p-6 lg:sticky lg:top-10">
            <p className="text-xs font-bold uppercase tracking-widest text-accent">{t("warmup.tips.badge")}</p>
            <h2 id="warmup-tips-title" className="mt-2 text-xl font-bold">{t("warmup.tips.title")}</h2>
            <p className="mt-1 text-sm text-muted-foreground">{t("warmup.tips.subtitle", { count: tipCount })}</p>

            <div aria-live={tipsPaused ? "polite" : "off"} aria-atomic="true" className="mt-6 min-h-64">
              <span className="inline-block rounded-full bg-secondary px-3 py-1 text-xs font-bold">
                {appName(tip.app)}
              </span>
              <div className="mt-4 flex items-start gap-3">
                <tip.Icon aria-hidden="true" className="mt-1 h-7 w-7 shrink-0 text-primary" />
                <h3 className="text-lg font-bold leading-snug">{t(`warmup.tips.items.${tip.key}.title`)}</h3>
              </div>
              <p className="mt-3 text-sm leading-relaxed">{t(`warmup.tips.items.${tip.key}.body`)}</p>
              <p className="mt-3 text-sm text-muted-foreground">
                <span className="font-bold text-foreground">{t("warmup.tips.where")} </span>
                {t(`warmup.tips.items.${tip.key}.where`)}
              </p>
              {tipSite && (
                <a href={tipSite} target="_blank" rel="noopener noreferrer"
                  className="mt-4 inline-flex items-center gap-1 text-sm font-bold underline underline-offset-4">
                  {t("warmup.tips.open", { app: appName(tip.app) })}
                  <ExternalLink aria-hidden="true" className="h-3.5 w-3.5" />
                  <span className="sr-only">{t("warmup.demoSites.newTab")}</span>
                </a>
              )}
            </div>

            {tipCount > 1 && (
              <div className="mt-6 flex items-center justify-between gap-2 border-t pt-4">
                <div className="flex gap-2">
                  <Button type="button" variant="outline" size="icon" onClick={() => showTip(-1)}
                    aria-label={t("warmup.tips.previous")}>
                    <ChevronLeft aria-hidden="true" className="h-4 w-4" />
                  </Button>
                  <Button type="button" variant="outline" size="icon" onClick={() => setTipsPaused(value => !value)}
                    aria-label={t(tipsPaused ? "warmup.tips.play" : "warmup.tips.pause")}>
                    {tipsPaused
                      ? <Play aria-hidden="true" className="h-4 w-4" />
                      : <Pause aria-hidden="true" className="h-4 w-4" />}
                  </Button>
                  <Button type="button" variant="outline" size="icon" onClick={() => showTip(1)}
                    aria-label={t("warmup.tips.next")}>
                    <ChevronRight aria-hidden="true" className="h-4 w-4" />
                  </Button>
                </div>
                <span className="text-xs text-muted-foreground">
                  {t("warmup.tips.position", { current: (tipIndex % tipCount) + 1, total: tipCount })}
                </span>
              </div>
            )}
          </aside>
        )}
      </div>
    </main>
  );
}
