import { Toaster } from "@/components/ui/toaster";
import { Toaster as Sonner } from "@/components/ui/sonner";
import { TooltipProvider } from "@/components/ui/tooltip";
import { QueryClient, QueryClientProvider, QueryCache, MutationCache } from "@tanstack/react-query";
import { reportHandledFailure } from "@/lib/appInsights";
import { BrowserRouter, Routes, Route, Outlet, Navigate } from "react-router-dom";
import { ThemeProvider } from "next-themes";
import { AuthProvider } from "@/context/AuthContext";
import Index from "./pages/Index";
import CategoryPage from "./pages/CategoryPage";
import ProductPage from "./pages/ProductPage";
import ProductsPage from "./pages/ProductsPage";
import CategoriesPage from "./pages/CategoriesPage";
import LoginPage from "./pages/LoginPage";
import CustomersPage from "./pages/CustomersPage";
import OrdersPage from "./pages/OrdersPage";
import ReviewsPage from "./pages/ReviewsPage";
import PromotionsPage from "./pages/PromotionsPage";
import CulturesPage from "./pages/CulturesPage";
import CurrenciesPage from "./pages/CurrenciesPage";
import StaleCartsPage from "./pages/StaleCartsPage";
import SearchPage from "./pages/SearchPage";
import CustomerStatsPage from "./pages/CustomerStatsPage";
import NotFound from "./pages/NotFound";
import StoresPage from "./pages/StoresPage";
import InventoryTransactionsPage from "./pages/InventoryTransactionsPage";
import ReportsPage from "./pages/ReportsPage";
import ProductProfitabilityPage from "./pages/ProductProfitabilityPage";
import LossMakersPage from "./pages/LossMakersPage";
import SlowMoversPage from "./pages/SlowMoversPage";
import GenerateOrderPage from "./pages/GenerateOrderPage";
import ShoppingSimulatorPage from "./pages/ShoppingSimulatorPage";
import AutoPromotionsPage from "./pages/AutoPromotionsPage";
import OrderPipelinePage from "./pages/OrderPipelinePage";
import WarehousePage from "./pages/WarehousePage";
import OAuthCallbackPage from "./pages/OAuthCallbackPage";
import { useRealTimeUpdates } from "./hooks/useRealTimeUpdates";
import { LiveUpdatesNotice } from "./components/LiveUpdatesNotice";
import RequireAuth from "./components/RequireAuth";
import MonitoringPage from "./pages/MonitoringPage";
import AiQualityPage from "./pages/AiQualityPage";
import FinancePage from "./pages/FinancePage";
import EmployeesPage from "./pages/people/EmployeesPage";
import DepartmentsShiftsPage from "./pages/people/DepartmentsShiftsPage";
import TimeAttendancePage from "./pages/people/TimeAttendancePage";
import StaffingPlanPage from "./pages/people/StaffingPlanPage";
import CompensationPage from "./pages/people/CompensationPage";
import RecruitingPage from "./pages/people/RecruitingPage";
import HrAssistantPage from "./pages/people/HrAssistantPage";
import NavGuard from "./components/NavGuard";
import BusinessReviewsPage from "./pages/executive/BusinessReviewsPage";

const queryClient = new QueryClient({
  queryCache: new QueryCache({ onError: error => reportHandledFailure(error, "query") }),
  mutationCache: new MutationCache({ onError: error => reportHandledFailure(error, "mutation") }),
});

/** Wrapper component inside QueryClientProvider so hooks work. */
const AppShell = () => {
  useRealTimeUpdates();
  return (
    <>
      <LiveUpdatesNotice />
      {/* NavGuard applies each nav item's access rule to its route. */}
      <NavGuard>
        <Outlet />
      </NavGuard>
    </>
  );
};

const App = () => (
  <ThemeProvider attribute="class" defaultTheme="light" enableSystem>
    <QueryClientProvider client={queryClient}>
      <TooltipProvider>
        <AuthProvider>
          <Toaster />
          <Sonner />
          <BrowserRouter>
            <Routes>
              <Route path="/login" element={<LoginPage />} />
              <Route path="/oauth/callback" element={<OAuthCallbackPage />} />
              <Route element={<RequireAuth />}>
                <Route element={<AppShell />}>
                  <Route path="/" element={<Index />} />
                  <Route path="/products" element={<ProductsPage />} />
                  <Route path="/categories" element={<CategoriesPage />} />
                  <Route
                    path="/category/:categoryId"
                    element={<CategoryPage />}
                  />
                  <Route path="/product/:productId" element={<ProductPage />} />
                  <Route path="/customers" element={<CustomersPage />} />
                  <Route
                    path="/customers/:customerId"
                    element={<CustomersPage />}
                  />
                  <Route path="/orders" element={<OrdersPage />} />
                  <Route path="/orders/:orderId" element={<OrdersPage />} />
                  <Route path="/stores" element={<StoresPage />} />
                  <Route path="/reviews" element={<ReviewsPage />} />
                  <Route path="/promotions" element={<PromotionsPage />} />
                  <Route path="/cultures" element={<CulturesPage />} />
                  <Route path="/currencies" element={<CurrenciesPage />} />
                  <Route path="/stale-carts" element={<StaleCartsPage />} />
                  {/* Utilities was retired; its features live in their own sections. */}
                  <Route path="/utilities" element={<Navigate to="/" replace />} />
                  <Route path="/customer-stats" element={<CustomerStatsPage />} />
                  <Route path="/search" element={<SearchPage />} />
                  <Route
                    path="/inventory-transactions"
                    element={<InventoryTransactionsPage />}
                  />
                  <Route path="/finance" element={<FinancePage />} />
                  <Route path="/people" element={<EmployeesPage />} />
                  <Route path="/people/departments" element={<DepartmentsShiftsPage />} />
                  <Route path="/people/time" element={<TimeAttendancePage />} />
                  <Route path="/people/staffing" element={<StaffingPlanPage />} />
                  <Route path="/people/compensation" element={<CompensationPage />} />
                  <Route path="/people/recruiting" element={<RecruitingPage />} />
                  <Route path="/people/assistant" element={<HrAssistantPage />} />
                  <Route path="/executive/reviews" element={<BusinessReviewsPage view="reviews" />} />
                  <Route path="/executive/advisor" element={<BusinessReviewsPage view="advisor" />} />
                  <Route path="/executive/recommendations" element={<BusinessReviewsPage view="recommendations" />} />
                  <Route path="/executive/memory" element={<BusinessReviewsPage view="memory" />} />
                  <Route path="/executive/collaboration" element={<BusinessReviewsPage view="collaboration" />} />
                  <Route path="/reports" element={<ReportsPage />} />
                  <Route
                    path="/product-profitability"
                    element={<ProductProfitabilityPage />}
                  />
                  <Route path="/loss-makers" element={<LossMakersPage />} />
                  <Route path="/slow-movers" element={<SlowMoversPage />} />
                  <Route path="/generate-order" element={<GenerateOrderPage />} />
                  <Route
                    path="/shopping-simulator"
                    element={<ShoppingSimulatorPage />}
                  />
                  <Route
                    path="/auto-promotions"
                    element={<AutoPromotionsPage />}
                  />
                  <Route path="/order-pipeline" element={<OrderPipelinePage />} />
                  <Route path="/warehouse" element={<WarehousePage />} />
                  <Route path="/monitoring" element={<MonitoringPage />} />
                  <Route path="/ai-quality" element={<AiQualityPage />} />
                  <Route path="*" element={<NotFound />} />
                </Route>
              </Route>
            </Routes>
          </BrowserRouter>
        </AuthProvider>
      </TooltipProvider>
    </QueryClientProvider>
  </ThemeProvider>
);

export default App;
