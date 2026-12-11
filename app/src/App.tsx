import { Toaster } from "@/components/ui/toaster";
import { Toaster as Sonner } from "@/components/ui/sonner";
import { TooltipProvider } from "@/components/ui/tooltip";
import { QueryClient, QueryClientProvider, QueryCache, MutationCache } from "@tanstack/react-query";
import { BrowserRouter, Routes, Route } from "react-router-dom";
import { CartProvider } from "@/context/CartContext";
import { AuthProvider } from "@/context/AuthContext";
import { RecentlyViewedProvider } from "@/context/RecentlyViewedContext";
import { CompareProvider } from "@/context/CompareContext";
import { LanguageProvider } from "@/context/LanguageContext";
import { CurrencyProvider } from "@/context/CurrencyContext";
import { UnitMeasureProvider } from "@/context/UnitMeasureContext";
import { ProductNamesProvider } from "@/context/ProductNamesContext";
import CompareBar from "@/components/CompareBar";
import { AIChatOverlay } from "@/components/AIChatOverlay";
import { AppInsightsContext } from "@microsoft/applicationinsights-react-js";
import { initAppInsights, reactPlugin, reportHandledFailure } from "@/lib/appInsights";
import "./i18n"; // Initialize i18next
import Index from "./pages/Index";
import CategoryPage from "./pages/CategoryPage";
import ProductPage from "./pages/ProductPage";
import CartPage from "./pages/CartPage";
import CheckoutPage from "./pages/CheckoutPage";
import OrderConfirmationPage from "./pages/OrderConfirmationPage";
import AuthPage from "./pages/AuthPage";
import ResetPasswordPage from "./pages/ResetPasswordPage";
import AccountPage from "./pages/AccountPage";
import SalePage from "./pages/SalePage";
import SearchPage from "./pages/SearchPage";
import OrderTrackingPage from "./pages/OrderTrackingPage";
import ReturnsPage from "./pages/ReturnsPage";
import FAQPage from "./pages/FAQPage";
import ComparePage from "./pages/ComparePage";
import HealthCheckPage from "./pages/HealthCheckPage";
import NotFound from "./pages/NotFound";
import HelpMeChoosePage from "./pages/HelpMeChoosePage";
import { useRealTimeUpdates } from "./hooks/useRealTimeUpdates";
import { LiveUpdatesNotice } from "./components/LiveUpdatesNotice";
import RequireAuth from "./components/RequireAuth";
import StorefrontWarmup from "./components/StorefrontWarmup";

const queryClient = new QueryClient({
  queryCache: new QueryCache({ onError: error => reportHandledFailure(error, "query") }),
  mutationCache: new MutationCache({ onError: error => reportHandledFailure(error, "mutation") }),
});

// Initialize Application Insights
initAppInsights();

/** Wrapper component inside QueryClientProvider so hooks work. */
const AppShell: React.FC<{ children: React.ReactNode }> = ({ children }) => {
  useRealTimeUpdates();
  return <><LiveUpdatesNotice />{children}</>;
};

const App = () => (
  <QueryClientProvider client={queryClient}>
    <LanguageProvider>
      <BrowserRouter future={{ v7_startTransition: true, v7_relativeSplatPath: true }}>
        <StorefrontWarmup>
          <AppShell>
            <AppInsightsContext.Provider value={reactPlugin}>
              <TooltipProvider>
                <CurrencyProvider>
                  <UnitMeasureProvider>
                    <ProductNamesProvider>
                      <AuthProvider>
                        <RecentlyViewedProvider>
                          <CompareProvider>
                            <CartProvider>
                              <Toaster />
                              <Sonner />
                              <CompareBar />
                              <AIChatOverlay />
                              <Routes>
                                <Route path="/" element={<Index />} />
                                <Route
                                  path="/category/:categoryId"
                                  element={<CategoryPage />}
                                />
                                <Route
                                  path="/product/:productId"
                                  element={<ProductPage />}
                                />
                                <Route path="/cart" element={<CartPage />} />
                                <Route path="/auth" element={<AuthPage />} />
                                <Route
                                  path="/reset-password"
                                  element={<ResetPasswordPage />}
                                />
                                <Route path="/sale" element={<SalePage />} />
                                <Route
                                  path="/search"
                                  element={<SearchPage />}
                                />
                                <Route element={<RequireAuth />}>
                                  <Route
                                    path="/checkout"
                                    element={<CheckoutPage />}
                                  />
                                  <Route
                                    path="/order-confirmation"
                                    element={<OrderConfirmationPage />}
                                  />
                                  <Route path="/account" element={<AccountPage />} />
                                  <Route
                                    path="/order-tracking"
                                    element={<OrderTrackingPage />}
                                  />
                                  <Route
                                    path="/order-tracking/:orderId"
                                    element={<OrderTrackingPage />}
                                  />
                                </Route>
                                <Route
                                  path="/returns"
                                  element={<ReturnsPage />}
                                />
                                <Route path="/faq" element={<FAQPage />} />
                                <Route
                                  path="/compare"
                                  element={<ComparePage />}
                                />
                                <Route
                                  path="/health"
                                  element={<HealthCheckPage />}
                                />
                                <Route
                                  path="/help-me-choose"
                                  element={<HelpMeChoosePage />}
                                />
                                {/* ADD ALL CUSTOM ROUTES ABOVE THE CATCH-ALL "*" ROUTE */}
                                <Route path="*" element={<NotFound />} />
                              </Routes>
                            </CartProvider>
                          </CompareProvider>
                        </RecentlyViewedProvider>
                      </AuthProvider>
                    </ProductNamesProvider>
                  </UnitMeasureProvider>
                </CurrencyProvider>
              </TooltipProvider>
            </AppInsightsContext.Provider>
          </AppShell>
        </StorefrontWarmup>
      </BrowserRouter>
    </LanguageProvider>
  </QueryClientProvider>
);

export default App;
