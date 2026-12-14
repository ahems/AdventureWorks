import type { ReactNode } from "react";
import { Link } from "react-router-dom";
import { Lock } from "lucide-react";
import AdminHeader from "@/components/AdminHeader";
import { useCan } from "@/hooks/useCan";

/**
 * Guards a page by OAuth scope. UI convenience only — the APIs behind the page
 * still enforce the same scope server-side.
 */
export default function RequireScope({
  scope,
  roleName,
  children,
}: {
  scope: string;
  roleName: string;
  children: ReactNode;
}) {
  if (useCan(scope)) return <>{children}</>;
  return (
    <div className="min-h-screen flex flex-col">
      <AdminHeader />
      <main className="flex-1 container mx-auto px-4 py-10">
        <div className="doodle-card p-8 max-w-xl mx-auto text-center" role="alert">
          <Lock className="w-10 h-10 mx-auto text-doodle-text/40 mb-3" />
          <h1 className="font-doodle text-2xl font-bold text-doodle-text mb-2">
            {roleName} access required
          </h1>
          <p className="font-doodle text-doodle-text/70 mb-4">
            Your role does not include the <code>{scope}</code> permission. Sign in as a{" "}
            {roleName} user to view this page.
          </p>
          <Link to="/" className="doodle-button inline-flex">Back to dashboard</Link>
        </div>
      </main>
    </div>
  );
}
