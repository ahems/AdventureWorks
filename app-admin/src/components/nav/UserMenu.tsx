import React from "react";
import { useNavigate } from "react-router-dom";
import { ArrowUpRight, ChevronDown, Factory, LogOut, Repeat, ShoppingCart } from "lucide-react";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { useAuth } from "@/context/AuthContext";
import { personaAvatarClass, personaForRole, roleLabel } from "@/lib/personas";
import { getAppUrl, getManufacturingUrl } from "@/lib/utils";

const itemClass = "font-doodle cursor-pointer gap-2";

const UserMenu: React.FC = () => {
  const { user, logout } = useAuth();
  const navigate = useNavigate();
  if (!user) return null;

  const persona = personaForRole(user.appRole);
  const storeUrl = getAppUrl();
  const manufacturingUrl = getManufacturingUrl();

  const switchPersona = () => {
    logout();
    navigate("/login", { replace: true });
  };

  return (
    <DropdownMenu>
      <DropdownMenuTrigger
        className="doodle-button flex items-center gap-2 py-1.5 px-2.5"
        aria-label={`Account menu for ${user.firstName}`}
        data-testid="user-menu-trigger"
      >
        <span className={`w-7 h-7 rounded-full ${personaAvatarClass(user.appRole)} flex items-center justify-center text-white text-xs font-bold`}>
          {user.firstName[0]}
          {user.lastName[0]}
        </span>
        <span className="hidden sm:flex flex-col items-start leading-tight">
          <span className="font-doodle text-sm">{user.firstName}</span>
          <span className="font-doodle text-[11px] text-doodle-text/60" data-testid="user-role-label">
            {roleLabel(user.appRole)}
          </span>
        </span>
        <ChevronDown className="w-4 h-4" />
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end" className="w-72 bg-doodle-bg border-2 border-doodle-text">
        <DropdownMenuLabel className="font-normal">
          <p className="font-doodle font-bold text-doodle-text">
            {user.firstName} {user.lastName}
          </p>
          {user.jobTitle && (
            <p className="font-doodle text-xs text-doodle-text/80" data-testid="user-job-title">
              {user.jobTitle}
            </p>
          )}
          <p className="font-doodle text-xs text-doodle-text/60 truncate">{user.email}</p>
          <p className="font-doodle text-xs text-doodle-green mt-1">{roleLabel(user.appRole)} role</p>
          {persona && <p className="font-doodle text-xs text-doodle-text/70 mt-1">{persona.summary}</p>}
        </DropdownMenuLabel>
        <DropdownMenuSeparator />
        <DropdownMenuItem className={itemClass} onSelect={switchPersona} data-testid="switch-persona">
          <Repeat className="w-4 h-4" />
          Switch persona…
        </DropdownMenuItem>
        {(storeUrl || manufacturingUrl) && <DropdownMenuSeparator />}
        {storeUrl && (
          <DropdownMenuItem asChild className={itemClass}>
            <a href={storeUrl} target="_blank" rel="noopener noreferrer">
              <ShoppingCart className="w-4 h-4" />
              Customer Store
              <ArrowUpRight className="w-3 h-3 ml-auto" aria-label="opens in a new tab" role="img" />
            </a>
          </DropdownMenuItem>
        )}
        {manufacturingUrl && (
          <DropdownMenuItem asChild className={itemClass}>
            <a href={manufacturingUrl} target="_blank" rel="noopener noreferrer">
              <Factory className="w-4 h-4" />
              Manufacturing Portal
              <ArrowUpRight className="w-3 h-3 ml-auto" aria-label="opens in a new tab" role="img" />
            </a>
          </DropdownMenuItem>
        )}
        <DropdownMenuSeparator />
        <DropdownMenuItem
          className={`${itemClass} text-doodle-accent`}
          onSelect={() => {
            logout();
            navigate("/");
          }}
        >
          <LogOut className="w-4 h-4" />
          Sign out
        </DropdownMenuItem>
      </DropdownMenuContent>
    </DropdownMenu>
  );
};

export default UserMenu;
