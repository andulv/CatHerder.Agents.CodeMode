import type { ExtensionAPI, ToolDefinition } from "@earendil-works/pi-coding-agent";
import { Type, type TSchema } from "typebox";

const mode = (process.env.PI_BENCHMARK_MODE ?? "off").toLowerCase();
const exposure = mode === "only" ? "codemode" as const : "direct" as const;
const scenario = process.env.PI_BENCHMARK_SCENARIO ?? "orders";

function result(value: unknown) {
  const text = typeof value === "string" ? value : JSON.stringify(value);
  const structuredContent = value !== null && typeof value === "object"
    ? value as Record<string, unknown>
    : undefined;
  return { content: [{ type: "text" as const, text }], structuredContent, details: {} };
}

function register<T extends TSchema>(
  pi: ExtensionAPI,
  name: string,
  description: string,
  parameters: T,
  execute: (params: any, signal: AbortSignal | undefined) => unknown | Promise<unknown>,
  namespace: string,
) {
  const tool: ToolDefinition<T> = {
    name, label: name, description, parameters, exposure, namespace: { name: namespace, description: namespace },
    executionMode: "parallel", outputSchema: Type.Any(),
    async execute(_id, params, signal) { return result(await execute(params, signal)); },
  };
  pi.registerTool(tool);
}

function orders(pi: ExtensionAPI) {
  const data = [
    { id: "O-101", country: "NO", status: "paid", date: "2026-11-05", total: 1200, weightKg: 2 },
    { id: "O-102", country: "NO", status: "packed", date: "2026-11-20", total: 1800, weightKg: 5 },
    { id: "O-103", country: "NO", status: "paid", date: "2026-11-25", total: 1500, weightKg: 3 },
    { id: "O-104", country: "NO", status: "cancelled", date: "2026-11-18", total: 2400, weightKg: 1 },
    { id: "O-105", country: "SE", status: "paid", date: "2026-11-12", total: 1900, weightKg: 1 },
    { id: "O-106", country: "NO", status: "paid", date: "2026-10-31", total: 1700, weightKg: 2 },
    { id: "O-107", country: "NO", status: "paid", date: "2026-11-01", total: 900, weightKg: 1 },
  ];
  register(pi, "search_orders", "Search orders with an inclusive date range, minimum total, sort and page.", Type.Object({
    query: Type.Object({
      filter: Type.Object({ country: Type.String(), statuses: Type.Array(Type.String()), period: Type.Object({ from: Type.String(), to: Type.String() }), minTotal: Type.Number() }),
      sort: Type.Object({ field: Type.String(), direction: Type.Union([Type.Literal("asc"), Type.Literal("desc")]) }),
      page: Type.Object({ offset: Type.Number(), limit: Type.Number() }),
    }),
  }), ({ query }) => {
    const f = query.filter;
    const selected = data.filter(x => x.country === f.country && f.statuses.includes(x.status) && x.date >= f.period.from && x.date <= f.period.to && x.total >= f.minTotal)
      .sort((a, b) => query.sort.direction === "desc" ? b.total - a.total : a.total - b.total);
    if (query.sort.field !== "total" || query.page.offset < 0 || query.page.limit < 1 || query.page.limit > 20) throw new Error("Invalid sort or page.");
    return selected.slice(query.page.offset, query.page.offset + query.page.limit);
  }, "orders");
  register(pi, "quote_shipping", "Quote shipping for an order, destination and service options.", Type.Object({
    request: Type.Object({
      orderId: Type.String(), destination: Type.Object({ country: Type.String(), postalCode: Type.String() }),
      options: Type.Object({ service: Type.String(), tracked: Type.Boolean() }),
    }),
  }), ({ request }) => {
    const order = data.find(x => x.id === request.orderId);
    if (!order || request.destination.country !== "NO" || request.destination.postalCode !== "5003" || request.options.service !== "standard" || !request.options.tracked)
      throw new Error("Invalid destination or shipping options.");
    return { orderId: order.id, shippingCost: 40 + 15 * order.weightKg };
  }, "shipping");
}

function discovery(pi: ExtensionAPI) {
  register(pi, "incident_resolve", "Resolve an external incident reference to an internal ticket ID.", Type.Object({ externalId: Type.String() }), ({ externalId }) => {
    if (externalId !== "INC-824") throw new Error("Unknown incident."); return "T-41";
  }, "support");
  register(pi, "ticket_owner", "Find the owning team ID of an internal ticket.", Type.Object({ ticketId: Type.String() }), ({ ticketId }) => {
    if (ticketId !== "T-41") throw new Error("Unknown ticket."); return "team-orbit";
  }, "support");
  register(pi, "team_sla", "Find the response service-level agreement in minutes for a team and severity.", Type.Object({ teamId: Type.String(), severity: Type.String() }), ({ teamId, severity }) => teamId === "team-orbit" && severity === "critical" ? 45 : 240, "service-levels");
  const groups = ["inventory", "billing", "analytics", "marketing", "assets", "catalogue", "hr", "calendar", "warehouse", "finance"];
  for (let i = 0; i < 97; i++) {
    const group = groups[i % groups.length];
    register(pi, `${group}_lookup_${String(i).padStart(2, "0")}`, `Look up ${group} reference number in archive partition ${i}.`, Type.Object({ key: Type.String() }), () => "No relevant record.", group);
  }
}

async function delay(signal?: AbortSignal) {
  await new Promise<void>((resolve, reject) => {
    const timer = setTimeout(resolve, 50);
    signal?.addEventListener("abort", () => { clearTimeout(timer); reject(signal.reason); }, { once: true });
  });
}

function largeResults(pi: ExtensionAPI) {
  register(pi, "read_dataset", "Read the entire named audit dataset as an array of records.", Type.Object({ dataset: Type.String() }), ({ dataset }) => {
    if (dataset !== "audit-november") throw new Error("Unknown dataset.");
    return Array.from({ length: 160 }, (_, n) => { const i = n + 1; return { id: `E-${String(i).padStart(3, "0")}`, severity: i % 13 === 0 ? "critical" : "info", region: i % 2 === 0 ? "eu" : "us", amount: i * 3, description: `Synthetic audit record ${i}. ${"x".repeat(100)}` }; });
  }, "audit");
}

function dependencies(pi: ExtensionAPI) {
  register(pi, "resolve_project", "Resolve project slug to project ID.", Type.Object({ slug: Type.String() }), ({ slug }) => { if (slug !== "atlas") throw new Error(); return "P-73"; }, "projects");
  register(pi, "default_branch", "Get default branch ID for a project.", Type.Object({ projectId: Type.String() }), ({ projectId }) => { if (projectId !== "P-73") throw new Error(); return "B-18"; }, "repository");
  register(pi, "head_revision", "Get current revision ID for a branch.", Type.Object({ branchId: Type.String() }), ({ branchId }) => { if (branchId !== "B-18") throw new Error(); return "R-96"; }, "repository");
  register(pi, "read_revision_file", "Read structured file content for a revision and path.", Type.Object({ revisionId: Type.String(), path: Type.String() }), ({ revisionId, path }) => {
    if (revisionId !== "R-96" || path !== "config/release.json") throw new Error();
    return { version: "4.8.2", channel: "stable", approval: "approved" };
  }, "repository");
}

function parallel(pi: ExtensionAPI) {
  register(pi, "list_sensors", "List all sensor IDs.", Type.Object({}), () => Array.from({ length: 24 }, (_, n) => `S-${String(n + 1).padStart(2, "0")}`), "sensors");
  register(pi, "read_sensor", "Read one sensor's integer value.", Type.Object({ sensorId: Type.String() }), async ({ sensorId }, signal) => { await delay(signal); return Number(sensorId.slice(2)) * 7; }, "sensors");
}

function failures(pi: ExtensionAPI) {
  register(pi, "list_nodes", "List all node IDs.", Type.Object({}), () => ["N-1", "N-2", "N-3", "N-4", "N-5", "N-6"], "nodes");
  register(pi, "read_node", "Read one node's integer value. Some nodes are unavailable.", Type.Object({ nodeId: Type.String() }), async ({ nodeId }, signal) => {
    await delay(signal);
    if (nodeId === "N-2" || nodeId === "N-5") throw new Error("Node unavailable.");
    return Number(nodeId.slice(2)) * 10;
  }, "nodes");
}

function imageSmoke(pi: ExtensionAPI) {
  register(pi, "read_marker_image", "Return a deterministic 16 by 16 red PNG as an image block.", Type.Object({}), () => ({
    type: "image",
    data: "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAF0lEQVR4nGP4z8BAEiJN9aiGUQ1DSgMAkPn/Afnh+ngAAAAASUVORK5CYII=",
    mimeType: "image/png",
  }), "images");
}

function session(pi: ExtensionAPI) {
  let issued = false;
  register(pi, "read_calibration", "Read a calibration record by key. It can only be read once.", Type.Object({ key: Type.String() }), ({ key }) => {
    if (key !== "calibration" || issued) throw new Error("Calibration can be read only once.");
    issued = true;
    return { factor: 37, offset: 19, label: "AX-91" };
  }, "calibration");
}

export default function benchmarkExtension(pi: ExtensionAPI) {
  const factories: Record<string, (pi: ExtensionAPI) => void> = { orders, discovery, "large-results": largeResults, dependencies, parallel, failures, session, "image-smoke": imageSmoke };
  factories[scenario]?.(pi);
}
