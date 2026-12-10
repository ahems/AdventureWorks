import React, {
  createContext,
  useContext,
  useState,
  useCallback,
  ReactNode,
  useEffect,
  useRef,
} from "react";
import { useTranslation } from "react-i18next";
import { toast } from "@/hooks/use-toast";
import { loginUser, loginRandomDemoUser, signupUser, updateUserProfile, type AuthResult } from "@/lib/authService";
import {
  setUserContext,
  clearUserContext,
  trackEvent,
  trackError,
} from "@/lib/appInsights";
import {
  clearEshopOAuthSession,
  restoreEshopOAuthSession,
} from "@/services/eshopOAuth";

interface User {
  id: string;
  email: string;
  firstName: string;
  lastName: string;
  businessEntityId: number;
  emailAddressId?: number;
  createdAt?: string;
}

interface AuthContextType {
  user: User | null;
  isLoading: boolean;
  login: (email: string, password: string) => Promise<boolean>;
  loginRandom: (locale: string) => Promise<boolean>;
  signup: (
    email: string,
    password: string,
    firstName: string,
    lastName: string,
  ) => Promise<boolean>;
  logout: () => void;
  updateProfile: (
    firstName: string,
    lastName: string,
    email: string,
  ) => Promise<boolean>;
  isAuthenticated: boolean;
}

const AuthContext = createContext<AuthContextType | undefined>(undefined);

// Session storage key for current user
const CURRENT_USER_KEY = "adventureworks_current_user";

export const AuthProvider: React.FC<{ children: ReactNode }> = ({
  children,
}) => {
  const [user, setUser] = useState<User | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const loginInFlight = useRef(false);
  const { t } = useTranslation("account");

  // Check for existing session on mount
  useEffect(() => {
    let cancelled = false;
    const restoreSession = async () => {
      localStorage.removeItem(CURRENT_USER_KEY);
      const storedUser = sessionStorage.getItem(CURRENT_USER_KEY);
      if (!storedUser) {
        clearEshopOAuthSession();
        setIsLoading(false);
        return;
      }

      try {
        const parsedUser = JSON.parse(storedUser) as User;
        if (
          !parsedUser.businessEntityId ||
          !(await restoreEshopOAuthSession())
        ) {
          throw new Error("Stored shop session has no valid OAuth credentials.");
        }
        if (!cancelled) setUser(parsedUser);
      } catch (error) {
        trackError("Unable to restore the e-shop OAuth session", error, {
          context: "AuthContext.restoreSession",
        });
        sessionStorage.removeItem(CURRENT_USER_KEY);
        clearEshopOAuthSession();
        if (!cancelled) {
          toast({
            title: "Please sign in again",
            description:
              "Your secure session has expired. Sign in to continue using your account.",
          });
        }
      } finally {
        if (!cancelled) setIsLoading(false);
      }
    };

    void restoreSession();
    return () => {
      cancelled = true;
    };
  }, []);

  const performLogin = useCallback(
    async (authenticate: () => Promise<AuthResult>, randomDemo = false): Promise<boolean> => {
      if (loginInFlight.current) return false;
      loginInFlight.current = true;
      setIsLoading(true);
      setUser(null);
      clearUserContext();
      sessionStorage.removeItem(CURRENT_USER_KEY);
      clearEshopOAuthSession();

      try {
        const result = await authenticate();

        if (!result.success) {
          clearEshopOAuthSession();
          toast({
            title: randomDemo ? t("auth.randomSignInFailed") : "Login Failed",
            description: randomDemo
              ? t(`auth.randomSignInErrors.${result.errorCode ?? "failed"}`)
              : result.error || "An error occurred during login.",
            variant: "destructive",
          });
          return false;
        }

        const userData = result.user;
        if (!userData) throw new Error("The sign-in response contained no user.");
        const user: User = {
          id: String(userData.businessEntityId),
          email: userData.email,
          firstName: userData.firstName,
          lastName: userData.lastName,
          businessEntityId: userData.businessEntityId,
          emailAddressId: userData.emailAddressId,
        };

        setUser(user);
        sessionStorage.setItem(CURRENT_USER_KEY, JSON.stringify(user));

        setUserContext(String(userData.businessEntityId));
        trackEvent("User_Login", {
          userId: userData.businessEntityId,
        });

        toast({
          title: "Welcome back!",
          description: `Good to see you again, ${userData.firstName}!`,
        });

        return true;
      } catch (error) {
        setUser(null);
        clearUserContext();
        sessionStorage.removeItem(CURRENT_USER_KEY);
        clearEshopOAuthSession();
        trackError("Unable to complete sign-in", error, { context: "AuthContext.performLogin" });
        toast({
          title: randomDemo ? t("auth.randomSignInFailed") : "Login Failed",
          description: randomDemo ? t("auth.randomSignInErrors.failed") : "An error occurred during login.",
          variant: "destructive",
        });
        return false;
      } finally {
        setIsLoading(false);
        loginInFlight.current = false;
      }
    },
    [t],
  );

  const login = useCallback(
    (email: string, password: string) => performLogin(() => loginUser(email, password)),
    [performLogin],
  );
  const loginRandom = useCallback(
    (locale: string) => performLogin(() => loginRandomDemoUser(locale), true),
    [performLogin],
  );

  const signup = useCallback(
    async (
      email: string,
      password: string,
      firstName: string,
      lastName: string,
    ): Promise<boolean> => {
      setIsLoading(true);
      setUser(null);
      clearUserContext();
      sessionStorage.removeItem(CURRENT_USER_KEY);
      clearEshopOAuthSession();

      const result = await signupUser(email, password, firstName, lastName);

      if (!result.success) {
        setIsLoading(false);
        toast({
          title: "Signup Failed",
          description: result.error || "An error occurred during signup.",
          variant: "destructive",
        });
        return false;
      }

      const userData = result.user!;
      const user: User = {
        id: String(userData.businessEntityId),
        email: userData.email,
        firstName: userData.firstName,
        lastName: userData.lastName,
        businessEntityId: userData.businessEntityId,
        emailAddressId: userData.emailAddressId,
      };

      setUser(user);
      sessionStorage.setItem(CURRENT_USER_KEY, JSON.stringify(user));
      setIsLoading(false);

      // Track signup event in Application Insights
      setUserContext(String(userData.businessEntityId));
      trackEvent("User_Signup", {
        userId: userData.businessEntityId,
      });

      return true;
    },
    [],
  );

  const logout = useCallback(() => {
    const userName = user?.firstName;
    const userId = user?.businessEntityId;

    // Track logout event in Application Insights
    if (userId) {
      trackEvent("User_Logout", {
        userId: userId,
      });
    }
    clearUserContext();

    // Clear user state and tab-scoped storage with its matching OAuth session.
    setUser(null);
    sessionStorage.removeItem(CURRENT_USER_KEY);
    localStorage.removeItem(CURRENT_USER_KEY);
    // Clear any DAB OAuth authorization so the next visitor browses anonymously
    // and cannot inherit the previous consumer's delegated token/role.
    clearEshopOAuthSession();

    toast({
      title: "Logged Out",
      description: `See you on the trails, ${userName}!`,
    });
  }, [user]);

  const updateProfile = useCallback(
    async (
      firstName: string,
      lastName: string,
      newEmail: string,
    ): Promise<boolean> => {
      if (!user) return false;

      setIsLoading(true);

      const result = await updateUserProfile(
        user.businessEntityId,
        user.emailAddressId || 0,
        firstName,
        lastName,
        newEmail,
        user.email,
      );

      if (!result.success) {
        setIsLoading(false);
        toast({
          title: "Update Failed",
          description:
            result.error || "An error occurred while updating your profile.",
          variant: "destructive",
        });
        return false;
      }

      const updatedUser: User = {
        ...user,
        firstName,
        lastName,
        email: newEmail,
      };

      setUser(updatedUser);
      sessionStorage.setItem(CURRENT_USER_KEY, JSON.stringify(updatedUser));
      setIsLoading(false);

      toast({
        title: "Profile Updated",
        description: "Your profile has been updated successfully!",
      });

      return true;
    },
    [user],
  );

  return (
    <AuthContext.Provider
      value={{
        user,
        isLoading,
        login,
        loginRandom,
        signup,
        logout,
        updateProfile,
        isAuthenticated: !!user,
      }}
    >
      {children}
    </AuthContext.Provider>
  );
};

export const useAuth = () => {
  const context = useContext(AuthContext);
  if (context === undefined) {
    throw new Error("useAuth must be used within an AuthProvider");
  }
  return context;
};
