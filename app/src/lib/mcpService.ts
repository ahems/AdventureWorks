/**
 * MCP Service - Communicates with AdventureWorks AI Agent
 * Calls AI Agent which uses MCP tools internally
 */

import { trackError } from "@/lib/appInsights";
import { getEshopAccessToken } from "@/services/eshopOAuth";
import { decodeTokenClaims } from "@/services/functionsAuth";

const getAgentEndpoint = (): string => {
  // Check for runtime config first (Azure deployment)
  if (typeof window !== "undefined" && window.APP_CONFIG?.API_FUNCTIONS_URL) {
    return `${window.APP_CONFIG.API_FUNCTIONS_URL}/api/agent`;
  }

  // Fallback to environment variable (local development)
  const functionsUrl = import.meta.env.VITE_API_FUNCTIONS_URL;
  if (functionsUrl) {
    return `${functionsUrl}/api/agent`;
  }

  // Last resort fallback
  return "/api/agent";
};

interface ChatMessage {
  role: string;
  content: string;
}

interface AgentChatRequest {
  message: string;
  conversationHistory: ChatMessage[];
  customerId?: number;
  userName?: string;
  cultureId?: string;
  threadId?: string;
}

interface AgentChatResponse {
  response: string;
  suggestedQuestions: string[];
  toolsUsed: string[];
  threadId?: string;
  monitoringSessionId?: string;
  safety?: {
    source: string;
    policy?: string;
    blocked: boolean;
  };
}

/**
 * Chat with the AI Agent (which uses MCP tools internally)
 */
export const chatWithAgent = async (
  message: string,
  conversationHistory: ChatMessage[],
  businessEntityId?: number,
  userName?: string,
  cultureId?: string,
  threadId?: string,
): Promise<AgentChatResponse> => {
  const endpoint = getAgentEndpoint();

  try {
    const functionsToken = await getEshopAccessToken("functions");
    const claims = functionsToken ? decodeTokenClaims(functionsToken) : null;
    // customer_id is 0 until a new consumer's first purchase; the server resolves identity itself.
    const customerId = Number(claims?.customer_id);
    if (
      !Number.isInteger(customerId) ||
      customerId < 0 ||
      !businessEntityId ||
      Number(claims?.business_entity_id) !== businessEntityId
    ) {
      throw new Error("Your customer session is unavailable. Please sign in again.");
    }
    // MCP validates this resource-bound token and enforces ownership server-side.
    const mcpToken = await getEshopAccessToken("mcp");
    if (!mcpToken) {
      throw new Error("Your secure session has expired. Please sign in again.");
    }
    const request: AgentChatRequest = {
      message,
      conversationHistory,
      customerId: customerId > 0 ? customerId : undefined,
      userName,
      cultureId,
      threadId,
    };
    const response = await fetch(`${endpoint}/chat`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Authorization: `Bearer ${mcpToken}`,
      },
      body: JSON.stringify(request),
    });

    if (!response.ok) {
      throw new Error(`Agent call failed: HTTP ${response.status} ${response.statusText}`);
    }

    const data = await response.json();
    const monitoringSessionId = data.MonitoringSessionId || data.monitoringSessionId;

    // Map API response (capital case) to interface (lowercase)
    const result: AgentChatResponse = {
      response: data.Response || data.response || "",
      suggestedQuestions:
        data.SuggestedQuestions || data.suggestedQuestions || [],
      toolsUsed: data.ToolsUsed || data.toolsUsed || [],
      threadId: data.ThreadId || data.threadId,
      monitoringSessionId: typeof monitoringSessionId === "string" && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(monitoringSessionId) ? monitoringSessionId : undefined,
      safety: data.safety || data.Safety,
    };
    if (!result.response.trim()) {
      throw new Error("The AI agent returned an empty response.");
    }

    return result;
  } catch (error) {
    trackError("Agent chat error", error, {
      service: "mcpService",
      function: "chatWithAgent",
    });
    throw error;
  }
};

/**
 * Get agent status
 */
export const getAgentStatus = async () => {
  const endpoint = getAgentEndpoint();

  try {
    const response = await fetch(`${endpoint}/status`, {
      method: "GET",
      headers: {
        "Content-Type": "application/json",
      },
    });

    if (!response.ok) {
      throw new Error(`Failed to get agent status: ${response.statusText}`);
    }

    return await response.json();
  } catch (error) {
    trackError("Failed to get agent status", error, {
      service: "mcpService",
      function: "getAgentStatus",
    });
    throw error;
  }
};

// Unused legacy MCP helpers: they target Functions /api/mcp/call and /api/mcp/tools,
// which do not exist. MCP tools are invoked server-side by the Foundry agents.
const getMCPEndpoint = (): string => {
  // Check for runtime config first (Azure deployment)
  if (typeof window !== "undefined" && window.APP_CONFIG?.API_FUNCTIONS_URL) {
    return `${window.APP_CONFIG.API_FUNCTIONS_URL}/api/mcp`;
  }

  // Fallback to environment variable (local development)
  const functionsUrl = import.meta.env.VITE_API_FUNCTIONS_URL;
  if (functionsUrl) {
    return `${functionsUrl}/api/mcp`;
  }

  // Last resort fallback
  return "/api/mcp";
};

interface McpToolRequest {
  name: string;
  arguments: Record<string, unknown>;
}

interface McpToolResponse {
  content: Array<{
    type: string;
    text: string;
  }>;
  isError: boolean;
}

/**
 * Call an MCP tool on the server
 */
export const callMCPTool = async (
  toolName: string,
  args: Record<string, unknown>,
): Promise<string> => {
  const endpoint = getMCPEndpoint();

  const request: McpToolRequest = {
    name: toolName,
    arguments: args,
  };

  try {
    const response = await fetch(`${endpoint}/call`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
      },
      body: JSON.stringify(request),
    });

    if (!response.ok) {
      throw new Error(`MCP call failed: ${response.statusText}`);
    }

    const data: McpToolResponse = await response.json();

    if (data.isError) {
      throw new Error(data.content[0]?.text || "Unknown error");
    }

    return data.content[0]?.text || "No response from server";
  } catch (error) {
    trackError("MCP tool call error", error, {
      service: "mcpService",
      function: "callMCPTool",
      toolName: name,
    });
    throw error;
  }
};

/**
 * Get available MCP tools
 */
export const listMCPTools = async () => {
  const endpoint = getMCPEndpoint();

  try {
    const response = await fetch(`${endpoint}/tools`, {
      method: "GET",
      headers: {
        "Content-Type": "application/json",
      },
    });

    if (!response.ok) {
      throw new Error(`Failed to list tools: ${response.statusText}`);
    }

    return await response.json();
  } catch (error) {
    trackError("Failed to list MCP tools", error, {
      service: "mcpService",
      function: "listMCPTools",
    });
    throw error;
  }
};
