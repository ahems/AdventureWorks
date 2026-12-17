/// <reference types="vite/client" />

interface ImportMetaEnv {
  readonly VITE_API_URL: string;
  readonly VITE_API_FUNCTIONS_URL?: string;
  readonly VITE_API_MCP_URL?: string;
  readonly VITE_APP_ADMIN_URL?: string;
  readonly VITE_APP_MANUFACTURING_URL?: string;
}

interface ImportMeta {
  readonly env: ImportMetaEnv;
}

// Runtime configuration injected by Docker entrypoint
interface AppConfig {
  API_URL: string;
  API_FUNCTIONS_URL?: string;
  API_MCP_URL?: string;
  APPINSIGHTS_CONNECTIONSTRING?: string;
  APP_ADMIN_URL?: string;
  APP_MANUFACTURING_URL?: string;
}

interface Window {
  APP_CONFIG?: AppConfig;
}
