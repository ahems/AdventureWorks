import React from "react";
import { Link, useLocation, useParams } from "react-router-dom";
import { Home } from "lucide-react";
import {
  Breadcrumb,
  BreadcrumbItem,
  BreadcrumbLink,
  BreadcrumbList,
  BreadcrumbPage,
  BreadcrumbSeparator,
} from "@/components/ui/breadcrumb";
import { useAdminCategoryById, useAdminProductById } from "@/hooks/useAdminProducts";
import { useScopeChecker } from "@/hooks/useCan";
import { findNavLocation, getLanding } from "@/navigation/navLocation";

interface Crumb {
  label: string;
  href?: string;
}

/**
 * Trail for detail pages only (Section › Page › record); list pages are already
 * identified by the section bar and sub-navigation.
 */
const AppBreadcrumb: React.FC = () => {
  const { pathname } = useLocation();
  const params = useParams();
  const location = findNavLocation(pathname);
  const can = useScopeChecker();

  const categoryId = pathname.startsWith("/category/") ? parseInt(params.categoryId || "") : 0;
  const productId = pathname.startsWith("/product/") ? parseInt(params.productId || "") : 0;
  const { data: category } = useAdminCategoryById(categoryId);
  const { data: product } = useAdminProductById(productId);

  if (!location?.isDetail) return null;

  let detail: string | undefined;
  if (categoryId) detail = category?.Name;
  else if (productId) detail = product?.Name;
  else if (params.orderId) detail = `Order #${params.orderId}`;
  else if (params.customerId) detail = `Customer #${params.customerId}`;

  const crumbs: Crumb[] = [
    { label: location.section.label, href: getLanding(location.section, can).to },
    { label: location.item.label, href: location.item.to },
  ];
  if (detail) crumbs.push({ label: detail });

  return (
    <div className="container mx-auto px-4 pt-4" data-testid="detail-breadcrumb">
      <Breadcrumb>
        <BreadcrumbList className="font-doodle">
          <BreadcrumbItem>
            <BreadcrumbLink asChild>
              <Link to="/" aria-label="Dashboard" className="flex items-center gap-1 text-doodle-text/60 hover:text-doodle-accent">
                <Home className="w-4 h-4" />
              </Link>
            </BreadcrumbLink>
          </BreadcrumbItem>
          {crumbs.map((crumb, index) => (
            <React.Fragment key={index}>
              <BreadcrumbSeparator className="text-doodle-text/40" />
              <BreadcrumbItem>
                {crumb.href && index < crumbs.length - 1 ? (
                  <BreadcrumbLink asChild>
                    <Link to={crumb.href} className="text-doodle-text/60 hover:text-doodle-accent transition-colors">
                      {crumb.label}
                    </Link>
                  </BreadcrumbLink>
                ) : (
                  <BreadcrumbPage className="text-doodle-text font-medium">{crumb.label}</BreadcrumbPage>
                )}
              </BreadcrumbItem>
            </React.Fragment>
          ))}
        </BreadcrumbList>
      </Breadcrumb>
    </div>
  );
};

export default AppBreadcrumb;
