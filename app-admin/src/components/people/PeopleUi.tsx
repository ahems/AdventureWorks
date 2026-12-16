import React from "react";
import { AlertTriangle, type LucideIcon } from "lucide-react";
import AdminHeader from "@/components/AdminHeader";
import Footer from "@/components/Footer";
import { FinanceWriteButton } from "@/components/finance/FinanceWriteButton";
import { Scopes } from "@/lib/permissions";
import { errorText } from "@/services/peopleService";

export const button =
  "doodle-button font-doodle text-sm px-3 py-1.5 inline-flex items-center gap-1.5 disabled:opacity-50 disabled:cursor-not-allowed";
export const smallButton =
  "doodle-button font-doodle text-xs px-2 py-1 inline-flex items-center gap-1 disabled:opacity-50 disabled:cursor-not-allowed";
export const inputClass = "border-2 border-doodle-text bg-white px-2 py-1.5 font-doodle text-sm";

/** Header + footer frame shared by every People page. */
export const PeoplePage = ({
  icon: Icon,
  title,
  subtitle,
  actions,
  children,
}: {
  icon: LucideIcon;
  title: string;
  subtitle: string;
  actions?: React.ReactNode;
  children: React.ReactNode;
}) => (
  <div className="min-h-screen flex flex-col">
    <AdminHeader />
    <main className="flex-1 pt-4">
      <section className="container mx-auto px-4 pb-8">
        <div className="doodle-card p-6 mb-6 flex flex-wrap items-start justify-between gap-4">
          <div>
            <h1 className="font-doodle text-3xl font-bold text-doodle-text flex items-center gap-2">
              <Icon className="w-7 h-7 text-doodle-accent" />
              {title}
            </h1>
            <p className="font-doodle text-sm text-doodle-text/60 mt-1">{subtitle}</p>
          </div>
          {actions && <div className="flex flex-wrap items-center gap-2">{actions}</div>}
        </div>
        {children}
      </section>
    </main>
    <Footer />
  </div>
);

export const Badge = ({ className = "", children, ...rest }: React.HTMLAttributes<HTMLSpanElement>) => (
  <span className={`inline-flex items-center gap-1 border px-1.5 py-0.5 text-[11px] font-doodle ${className}`} {...rest}>
    {children}
  </span>
);

export const Kpi = ({
  label,
  value,
  tone,
  hint,
}: {
  label: string;
  value: React.ReactNode;
  tone?: "good" | "bad";
  hint?: string;
}) => (
  <div className="doodle-card p-4">
    <p className="font-doodle text-xs uppercase tracking-wide text-doodle-text/60">{label}</p>
    <p
      className={`font-doodle text-2xl font-bold ${
        tone === "bad" ? "text-doodle-accent" : tone === "good" ? "text-doodle-green" : "text-doodle-text"
      }`}
    >
      {value}
    </p>
    {hint && <p className="font-doodle text-xs text-doodle-text/50 mt-1">{hint}</p>}
  </div>
);

export const ErrorCard = ({ error }: { error: unknown }) => (
  <div className="doodle-card p-6 flex items-center gap-2 text-doodle-accent font-doodle" role="alert">
    <AlertTriangle className="w-5 h-5" />
    {errorText(error)}
  </div>
);

export const Empty = ({ children }: { children: React.ReactNode }) => (
  <p className="font-doodle text-sm text-doodle-text/60 py-4 text-center">{children}</p>
);

type WriteButtonProps = React.ComponentProps<typeof FinanceWriteButton>;

/**
 * A People write control: visible but disabled (with the reason) without the scope.
 * UI gating only — the Functions routes enforce people.write / people.pay.write.
 */
export const PeopleWriteButton = React.forwardRef<HTMLButtonElement, WriteButtonProps>(
  ({ scope = Scopes.PeopleWrite, deniedReason, ...props }, ref) => (
    <FinanceWriteButton
      ref={ref}
      scope={scope}
      deniedReason={
        deniedReason ??
        (scope === Scopes.PeoplePayWrite
          ? "Requires HR pay approval (people.pay.write)."
          : "Read-only: requires the HR role (people.write).")
      }
      {...props}
    />
  ),
);
PeopleWriteButton.displayName = "PeopleWriteButton";

const STATUS_STYLES: Record<string, string> = {
  Open: "border-doodle-text/40 text-doodle-text/70",
  Submitted: "border-doodle-blue text-doodle-blue",
  Approved: "border-doodle-green text-doodle-green",
  Rejected: "border-doodle-accent text-doodle-accent",
  Corrected: "border-amber-500 text-amber-700",
  Pending: "border-amber-500 text-amber-700",
  Cancelled: "border-doodle-text/30 text-doodle-text/50",
  Draft: "border-amber-500 text-amber-700",
  Published: "border-doodle-green text-doodle-green",
  Posted: "border-doodle-green text-doodle-green",
  Locked: "border-doodle-text/40 text-doodle-text/70",
  Reconciled: "border-doodle-green text-doodle-green",
};

export const StatusBadge = ({ status }: { status: string }) => (
  <Badge className={STATUS_STYLES[status] ?? "border-doodle-text/40"}>{status}</Badge>
);
