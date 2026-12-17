import type { ReactNode } from "react";
import { Link, useLocation, useNavigate } from "react-router-dom";
import { Lock, LogIn } from "lucide-react";
import AdminHeader from "@/components/AdminHeader";
import Footer from "@/components/Footer";
import { useAuth } from "@/context/AuthContext";
import { useCan } from "@/hooks/useCan";
import { personaLoginUrl, personaWithScope } from "@/lib/personas";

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
  const allowed = useCan(scope);
  const { user, logout } = useAuth();
  const location = useLocation();
  const navigate = useNavigate();
  if (allowed) return <>{children}</>;

  const persona = personaWithScope(scope, user?.appRole);
  const returnTo = location.pathname + location.search;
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
            Your role does not include the <code>{scope}</code> permission.
            {persona
              ? ` ${persona.firstName} (${persona.roleLabel}) can open this page.`
              : ` Sign in as a ${roleName} user to view this page.`}
          </p>
          <div className="flex flex-wrap justify-center gap-3">
            {persona && (
              <button
                type="button"
                onClick={() => {
                  logout();
                  navigate(personaLoginUrl(persona, returnTo), { replace: true });
                }}
                className="doodle-button doodle-button-primary inline-flex items-center gap-2"
                data-testid="switch-persona-cta"
              >
                <LogIn className="w-4 h-4" />
                Sign in as {persona.firstName}
              </button>
            )}
            <Link to="/" className="doodle-button inline-flex">Back to dashboard</Link>
          </div>
        </div>
      </main>
      <Footer />
    </div>
  );
}
