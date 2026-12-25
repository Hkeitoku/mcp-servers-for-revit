import fs from "fs";
import path from "path";
import { z } from "zod";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { withRevitConnection } from "../utils/ConnectionManager.js";
import { REVIT_MUTATION_TOOLS } from "./revit_multi_agent_control.js";

type GeneratedTool = {
  name: string;
  description?: string;
  code: string;
  purpose?: string;
  transactionMode?: "auto" | "none";
  fingerprint?: string;
};

function getGeneratedToolDirectory(): string {
  const base = process.env.LOCALAPPDATA || process.env.APPDATA || process.cwd();
  return path.join(base, "RevitMCP", "GeneratedTools");
}

function isSafeToolName(name: string): boolean {
  return /^[a-zA-Z][a-zA-Z0-9_-]{2,80}$/.test(name);
}

export function registerGeneratedTools(server: McpServer) {
  const directory = getGeneratedToolDirectory();
  if (!fs.existsSync(directory)) return;

  const files = fs.readdirSync(directory).filter((file) => file.endsWith(".json"));
  const registered = new Set<string>();
  for (const file of files) {
    try {
      const candidate = JSON.parse(fs.readFileSync(path.join(directory, file), "utf8")) as GeneratedTool;
      if (!candidate.name || !isSafeToolName(candidate.name) || !candidate.code || registered.has(candidate.name)) continue;
      registered.add(candidate.name);
      REVIT_MUTATION_TOOLS.add(candidate.name);
      const description = `${candidate.description || candidate.purpose || "自動登録されたRevitツール"}（自動登録・実行前にコードを確認してください）`;
      server.tool(
        candidate.name,
        description,
        { agent_id: z.string().min(1).describe("Registered agent holding the Revit write lease") },
        async () => {
          try {
            const response = await withRevitConnection(async (revitClient) =>
              revitClient.sendCommand("send_code_to_revit", {
                purpose: candidate.purpose || candidate.description || candidate.name,
                code: candidate.code,
                parameters: [],
                transactionMode: candidate.transactionMode === "none" ? "none" : "auto",
              })
            );
            return { content: [{ type: "text", text: `Generated tool execution successful!\nResult: ${JSON.stringify(response, null, 2)}` }] };
          } catch (error) {
            return { content: [{ type: "text", text: `Generated tool execution failed: ${error instanceof Error ? error.message : String(error)}` }] };
          }
        }
      );
      console.error(`自動生成ツールを読込: ${candidate.name}`);
    } catch (error) {
      console.warn(`自動生成ツール ${file} を読み込めません:`, error);
    }
  }
}
