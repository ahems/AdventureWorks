import { useLocation, Link } from "react-router-dom";
import { useEffect } from "react";
import { Home } from "lucide-react";
import AdminHeader from "@/components/AdminHeader";
import Footer from "@/components/Footer";

const NotFound = () => {
  const location = useLocation();

  useEffect(() => {
    console.error("404 Error: User attempted to access non-existent route:", location.pathname);
  }, [location.pathname]);

  return (
    <div className="min-h-screen flex flex-col bg-doodle-bg">
      <AdminHeader />
      <main className="flex-1 flex items-center justify-center py-10">
      <div className="text-center max-w-md mx-auto px-4">
        <div className="doodle-card p-8 md:p-12">
          <span className="text-8xl block mb-6">🗺️</span>
          <h1 className="font-doodle text-5xl font-bold text-doodle-text mb-2">404</h1>
          <h2 className="font-doodle text-2xl font-bold text-doodle-text mb-4">
            Trail Not Found!
          </h2>
          <p className="font-doodle text-doodle-text/70 mb-8">
            Looks like you've wandered off the beaten path. Don't worry, even the best adventurers get lost sometimes!
          </p>
          <div className="flex flex-col sm:flex-row gap-3 justify-center">
            <Link 
              to="/" 
              className="doodle-button doodle-button-primary inline-flex items-center justify-center gap-2"
            >
              <Home className="w-4 h-4" />
              Back to Camp
            </Link>
          </div>
          <p className="font-doodle text-sm text-doodle-text/60 mt-6">
            Tip: press <kbd className="font-mono border border-doodle-text/30 rounded px-1">Ctrl K</kbd> to find any page.
          </p>
        </div>
      </div>
      </main>
      <Footer />
    </div>
  );
};

export default NotFound;
