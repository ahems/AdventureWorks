import React from "react";
import { Link } from "react-router-dom";
import { ArrowRight, Clock, Lock, Package, ShoppingBag, Sparkles, Star, Users } from "lucide-react";
import AdminHeader from "@/components/AdminHeader";
import Footer from "@/components/Footer";
import { KpiSkeleton, ListSkeleton } from "@/components/LoadingSkeletons";
import AiAgentChat from "@/components/AiAgentChat";
import { AiBadge } from "@/components/nav/NavPrimitives";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { useAuth } from "@/context/AuthContext";
import { useScopeChecker } from "@/hooks/useCan";
import { useDashboardStats, getOrderStatusLabel } from "@/hooks/useDashboardStats";
import { personaForRole, roleLabel } from "@/lib/personas";
import { Scopes } from "@/lib/permissions";
import { NAV_ACTIONS, NAV_SECTIONS } from "@/navigation/navConfig";
import { findItemById, getLanding, isAllowed, visibleItems } from "@/navigation/navLocation";

const tileClass = "doodle-card p-4 md:p-6 hover:border-doodle-accent transition-colors group";

const Index: React.FC = () => {
  const { user } = useAuth();
  const can = useScopeChecker();
  const canCounts = can(Scopes.SalesRead);
  const canOrders = can(Scopes.OrdersRead);
  const canCustomers = can(Scopes.CustomersRead);
  const { data: stats, isLoading: statsLoading } = useDashboardStats({
    counts: canCounts,
    recentOrders: canOrders,
  });

  const persona = personaForRole(user?.appRole);
  const startHere = (persona?.startHere ?? [])
    .map(findItemById)
    .filter((item): item is NonNullable<typeof item> => !!item && isAllowed(item.access, can));
  const actions = NAV_ACTIONS.filter((a) => isAllowed(a.access, can));
  const reviewsToModerate = stats?.reviewsToModerate ?? 0;
  const pendingOrders = stats?.pendingOrders ?? 0;
  const recentOrders = stats?.recentOrders ?? [];

  return (
    <div className="min-h-screen flex flex-col">
      <AdminHeader />
      <main className="flex-1">
        {/* Welcome + persona orientation */}
        <section className="container mx-auto px-4 py-8">
          <div className="doodle-card p-6 md:p-8">
            <h1 className="font-doodle text-2xl md:text-4xl font-bold text-doodle-text mb-2">
              Welcome back, {user?.firstName}! 👋
            </h1>
            <p className="font-doodle text-doodle-text/70" data-testid="persona-summary">
              You're signed in to the Business Management Portal as{" "}
              <span className="font-bold text-doodle-text">{roleLabel(user?.appRole)}</span>
              {persona ? ` — ${persona.summary}` : "."}
            </p>
            {startHere.length > 0 && (
              <div className="mt-4 flex flex-wrap items-center gap-2" data-testid="start-here">
                <span className="font-doodle text-sm text-doodle-text/60 mr-1">Start here:</span>
                {startHere.map((item) => (
                  <Link
                    key={item.id}
                    to={item.to!}
                    className="doodle-button inline-flex items-center gap-2 py-1.5 px-3 text-sm"
                  >
                    <item.icon className="w-4 h-4" />
                    {item.label}
                    {item.ai && <AiBadge />}
                  </Link>
                ))}
              </div>
            )}
          </div>
        </section>

        {/* KPIs: only figures this persona may read */}
        {canCounts && (
          <section className="container mx-auto px-4 pb-8">
            {statsLoading ? (
              <KpiSkeleton count={4} />
            ) : (
              <div className="grid grid-cols-2 lg:grid-cols-4 gap-4 md:gap-6">
                <Link to="/products" className={tileClass}>
                  <Package className="w-8 h-8 text-doodle-accent mb-3 group-hover:scale-110 transition-transform" />
                  <p className="font-doodle text-3xl md:text-4xl font-bold text-doodle-text">
                    {stats?.totalProducts?.toLocaleString() ?? "—"}
                  </p>
                  <p className="font-doodle text-sm text-doodle-text/60">Products</p>
                </Link>
                {canCustomers && (
                  <Link to="/customers" className={tileClass}>
                    <Users className="w-8 h-8 text-doodle-green mb-3 group-hover:scale-110 transition-transform" />
                    <p className="font-doodle text-3xl md:text-4xl font-bold text-doodle-text">
                      {stats?.totalCustomers?.toLocaleString() ?? "—"}
                    </p>
                    <p className="font-doodle text-sm text-doodle-text/60">Customers</p>
                  </Link>
                )}
                {canOrders && (
                  <Link to="/orders" className={tileClass}>
                    <div className="flex items-center justify-between mb-3">
                      <ShoppingBag className="w-8 h-8 text-doodle-blue group-hover:scale-110 transition-transform" />
                      {pendingOrders > 0 && (
                        <span className="bg-doodle-accent text-white font-doodle text-xs font-bold px-2 py-1 border-2 border-doodle-text">
                          {pendingOrders} pending
                        </span>
                      )}
                    </div>
                    <p className="font-doodle text-3xl md:text-4xl font-bold text-doodle-text">
                      {stats?.totalOrders?.toLocaleString() ?? "—"}
                    </p>
                    <p className="font-doodle text-sm text-doodle-text/60">Orders</p>
                  </Link>
                )}
                <Link to="/reviews" className={tileClass}>
                  <Star className="w-8 h-8 text-doodle-accent mb-3 group-hover:scale-110 transition-transform" />
                  <p className="font-doodle text-3xl md:text-4xl font-bold text-doodle-text">
                    {reviewsToModerate.toLocaleString()}
                  </p>
                  <p className="font-doodle text-sm text-doodle-text/60">Reviews to moderate</p>
                </Link>
              </div>
            )}
          </section>
        )}

        {/* Launchpad: every section and page, locked ones explained */}
        <section className="container mx-auto px-4 pb-8" aria-labelledby="launchpad-heading">
          <h2 id="launchpad-heading" className="font-doodle text-xl font-bold text-doodle-text mb-4">
            Explore the portal
          </h2>
          <div className="grid gap-4 md:grid-cols-2 xl:grid-cols-3" data-testid="launchpad">
            {NAV_SECTIONS.map((section) => {
              const landing = getLanding(section, can);
              return (
                <div key={section.id} className="doodle-card p-5 flex flex-col" data-testid={`launchpad-${section.id}`}>
                  <div className="flex items-start gap-3 mb-3">
                    <section.icon className="w-7 h-7 text-doodle-accent shrink-0" />
                    <div className="min-w-0">
                      <h3 className="font-doodle text-lg font-bold text-doodle-text leading-tight">{section.label}</h3>
                      <p className="font-doodle text-sm text-doodle-text/60">{section.description}</p>
                    </div>
                  </div>
                  <ul className="flex flex-wrap gap-x-3 gap-y-1.5 mb-3">
                    {visibleItems(section).map((item) => {
                      const allowed = isAllowed(item.access, can);
                      if (!allowed) {
                        return (
                          <li key={item.id}>
                            <Tooltip>
                              <TooltipTrigger asChild>
                                <span
                                  tabIndex={0}
                                  aria-disabled="true"
                                  className="font-doodle text-sm text-doodle-text/40 inline-flex items-center gap-1 cursor-not-allowed"
                                >
                                  {item.label}
                                  <Lock className="w-3 h-3" aria-hidden="true" />
                                  <span className="sr-only">({item.access!.hint})</span>
                                </span>
                              </TooltipTrigger>
                              <TooltipContent>{item.access!.hint}</TooltipContent>
                            </Tooltip>
                          </li>
                        );
                      }
                      const content = (
                        <>
                          {item.label}
                          {item.ai && <AiBadge />}
                        </>
                      );
                      return (
                        <li key={item.id}>
                          {item.href ? (
                            <a
                              href={item.href()}
                              target="_blank"
                              rel="noopener noreferrer"
                              className="font-doodle text-sm text-doodle-link hover:text-doodle-accent inline-flex items-center gap-1"
                            >
                              {content} ↗
                            </a>
                          ) : (
                            <Link
                              to={item.to!}
                              className="font-doodle text-sm text-doodle-link hover:text-doodle-accent inline-flex items-center gap-1"
                            >
                              {content}
                            </Link>
                          )}
                        </li>
                      );
                    })}
                  </ul>
                  {!landing.locked && (
                    <Link
                      to={landing.to}
                      className="mt-auto font-doodle text-sm text-doodle-accent hover:text-doodle-green inline-flex items-center gap-1"
                    >
                      Open {section.label} <ArrowRight className="w-3 h-3" />
                    </Link>
                  )}
                </div>
              );
            })}
          </div>
        </section>

        {/* AI Data Assistant */}
        <section className="container mx-auto px-4 pb-8">
          <div className="mb-4">
            <h2 className="font-doodle text-xl font-bold text-doodle-text flex items-center gap-2">
              🤖 AI Data Assistant
            </h2>
            <p className="font-doodle text-sm text-doodle-text/60">
              Ask questions about your business data using natural language
            </p>
          </div>
          <AiAgentChat />
        </section>

        {(actions.length > 0 || canOrders) && (
          <section className="container mx-auto px-4 pb-8">
            <div className="grid grid-cols-1 lg:grid-cols-2 gap-6">
              {actions.length > 0 && (
                <div className="doodle-card p-6" data-testid="ai-actions">
                  <h2 className="font-doodle text-xl font-bold text-doodle-text mb-4 flex items-center gap-2">
                    <Sparkles className="w-5 h-5 text-violet-600" />
                    AI generators
                  </h2>
                  <div className="space-y-3">
                    {actions.map((action) => (
                      <Link
                        key={action.id}
                        to={action.to}
                        className="flex items-center justify-between gap-3 p-3 border-2 border-doodle-text/20 hover:border-doodle-accent transition-colors"
                      >
                        <span className="font-doodle text-doodle-text flex items-center gap-2">
                          <action.icon className="w-4 h-4 text-violet-600" />
                          {action.label}
                        </span>
                        <span className="font-doodle text-xs text-doodle-text/50 text-right hidden sm:inline">
                          {action.description}
                        </span>
                      </Link>
                    ))}
                  </div>
                </div>
              )}

              {canOrders && (
                <div className="doodle-card p-6">
                  <h2 className="font-doodle text-xl font-bold text-doodle-text mb-4 flex items-center gap-2">
                    <Clock className="w-5 h-5 text-doodle-green" />
                    Recent Orders
                  </h2>
                  {statsLoading ? (
                    <ListSkeleton count={5} />
                  ) : (
                    <div className="space-y-3">
                      {recentOrders.map((order) => (
                        <Link
                          key={order.SalesOrderID}
                          to={`/orders?orderId=${order.SalesOrderID}`}
                          className="flex items-center justify-between p-3 border-2 border-doodle-text/20 hover:border-doodle-accent transition-colors"
                        >
                          <div>
                            <span className="font-doodle text-doodle-text font-bold">#{order.SalesOrderID}</span>
                            <p className="font-doodle text-xs text-doodle-text/60">
                              {new Date(order.OrderDate).toLocaleDateString()}
                            </p>
                          </div>
                          <div className="flex items-center gap-2">
                            <span
                              className={`font-doodle text-xs px-2 py-1 border-2 border-doodle-text ${
                                order.Status === 5
                                  ? "bg-doodle-blue/20 text-doodle-blue"
                                  : order.Status === 6
                                    ? "bg-doodle-accent/20 text-doodle-accent"
                                    : "bg-doodle-text/10 text-doodle-text"
                              }`}
                            >
                              {getOrderStatusLabel(order.Status)}
                            </span>
                            <span className="font-doodle text-sm text-doodle-text">${order.TotalDue.toFixed(2)}</span>
                          </div>
                        </Link>
                      ))}
                    </div>
                  )}
                  <Link
                    to="/orders"
                    className="block mt-4 text-center font-doodle text-doodle-accent hover:text-doodle-green transition-colors"
                  >
                    View all orders →
                  </Link>
                </div>
              )}
            </div>
          </section>
        )}
      </main>
      <Footer />
    </div>
  );
};

export default Index;
