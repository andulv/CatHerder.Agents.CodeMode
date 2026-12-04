using System.ComponentModel;
using System.Text.Json.Serialization;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Extensions.AI;

namespace MafBenchmark;

// These fixtures are entirely synthetic and use no network or external services.
public static class Scenarios
{
    public static readonly string[] Names = ["orders", "discovery", "large-results", "dependencies", "parallel", "failures", "session", "small", "search-fetch"];

    public static BenchmarkCase Create(string name) => name switch
    {
        "orders" => Orders(), "discovery" => Discovery(), "large-results" => LargeResults(),
        "dependencies" => Dependencies(), "parallel" => Parallel(), "failures" => Failures(),
        "session" => Session(), "small" => Small(), "search-fetch" => SearchFetch(), _ => throw new ArgumentException("Unknown scenario: " + name)
    };

    private static CodeModeFunctionTool Tool(Delegate fn, string name, string description, string ns,
        bool deferred = false, string? namespaceDescription = null) =>
        new(AIFunctionFactory.Create(fn, name, description), ns,
            deferred ? CodeModeExposure.Deferred : CodeModeExposure.Direct,
            NamespaceDescription: namespaceDescription);

    private static BenchmarkCase Small()
    {
        var ledger = new CallLedger();
        int Stock(string sku)
        {
            ledger.Mark(sku == "SKU-27" ? "stock:SKU-27" : "decoy:stock");
            return sku == "SKU-27" ? 17 : 0;
        }
        int Price(string sku) { ledger.Mark("decoy:price"); return 900; }
        return new("small", "Two tools, one necessary lookup",
            [Tool((Func<string,int>)Stock, "stock", "Find available stock for a SKU.", "inventory"),
             Tool((Func<string,int>)Price, "price", "Find the price of a SKU.", "inventory")],
            [new("""
                Find the available stock for SKU-27. Return JSON {"available":0}. Use only the necessary tool.
                """, """{"available":17}""", """
                return {available:await tools.stock({sku:"SKU-27"})};
                """)], ["stock:SKU-27"], ledger);
    }

    private static BenchmarkCase SearchFetch()
    {
        var ledger = new CallLedger();
        int searched = 0;
        object[] Search(string query)
        {
            ledger.Mark("search:" + query);
            Interlocked.Exchange(ref searched, 1);
            return [
                new { id = "DOC-A7", title = "Orion release guide", status = "draft", revision = 8, excerpt = "Proposed release settings, not approved." },
                new { id = "DOC-B4", title = "Orion release guide", status = "approved", revision = 6, excerpt = "Superseded approved release." },
                new { id = "DOC-K9", title = "Orion release guide", status = "approved", revision = 7, excerpt = "Current approved release settings." },
                new { id = "DOC-Q2", title = "Orion operations guide", status = "approved", revision = 10, excerpt = "Operations, not release." }
            ];
        }
        object Fetch(string id)
        {
            if (Volatile.Read(ref searched) == 0 || id != "DOC-K9")
            {
                ledger.Mark("decoy:fetch:" + id);
                throw new ArgumentException("Select the correct document from search results first.");
            }
            ledger.Mark("fetch:" + id);
            return new { id, owner = "release-team", version = "7.3.1", retentionDays = 45 };
        }
        return new("search-fetch", "Search, select a matching record, then fetch its details",
            [Tool((Func<string,object[]>)Search, "search_docs", "Search documents by query; return IDs, titles, approval status, revision and excerpts.", "docs"),
             Tool((Func<string,object>)Fetch, "fetch_doc", "Fetch the complete document by its ID.", "docs") with { Exposure = CodeModeExposure.CodeMode },
             Tool((Func<string,string>)(id => { ledger.Mark("decoy:archive"); return "archive"; }), "read_archive", "Read an archived record.", "archive", true)],
            [new("""
                Search using the exact query Orion release guide. From the results, choose the highest revision of the approved document titled Orion release guide.
                Fetch only that document, then return JSON {"id":"...","owner":"...","version":"...","retentionDays":0}.
                """, """{"id":"DOC-K9","owner":"release-team","version":"7.3.1","retentionDays":45}""", """
                const matches=await tools.search_docs({query:"Orion release guide"});
                const hit=matches.filter(x=>x.title==="Orion release guide" && x.status==="approved").sort((a,b)=>b.revision-a.revision)[0];
                return await tools.fetch_doc({id:hit.id});
                """)], ["search:Orion release guide","fetch:DOC-K9"], ledger);
    }

    private static BenchmarkCase Orders()
    {
        var ledger = new CallLedger();
        Order[] data =
        [
            new("O-101", "NO", "paid", "2026-11-05", 1200, 2),
            new("O-102", "NO", "packed", "2026-11-20", 1800, 5),
            new("O-103", "NO", "paid", "2026-11-25", 1500, 3),
            new("O-104", "NO", "cancelled", "2026-11-18", 2400, 1),
            new("O-105", "SE", "paid", "2026-11-12", 1900, 1),
            new("O-106", "NO", "paid", "2026-10-31", 1700, 2),
            new("O-107", "NO", "paid", "2026-11-01", 900, 1)
        ];
        Order[] Search(OrderQuery query)
        {
            var f = query.Filter;
            var correct = f.Country == "NO" && f.Statuses.Order().SequenceEqual(new[] { "packed", "paid" }) &&
                f.Period.From == "2026-11-01" && f.Period.To == "2026-11-30" && f.MinTotal == 1000 &&
                query.Sort.Field == "total" && query.Sort.Direction == "desc" && query.Page.Offset == 0 && query.Page.Limit == 10;
            ledger.Mark(correct ? "orders:query" : "orders:other-query");
            var selected = data.Where(x => x.Country == f.Country && f.Statuses.Contains(x.Status) &&
                string.CompareOrdinal(x.Date, f.Period.From) >= 0 && string.CompareOrdinal(x.Date, f.Period.To) <= 0 &&
                x.Total >= f.MinTotal);
            if (query.Sort.Field != "total" || query.Sort.Direction is not ("asc" or "desc") ||
                query.Page.Offset < 0 || query.Page.Limit is < 1 or > 20)
                throw new ArgumentException("Invalid sort or page.");
            return (query.Sort.Direction == "desc" ? selected.OrderByDescending(x => x.Total) : selected.OrderBy(x => x.Total))
                .Skip(query.Page.Offset).Take(query.Page.Limit).ToArray();
        }
        Quote QuoteOrder(Shipment request)
        {
            var order = data.Single(x => x.Id == request.OrderId);
            if (request.Destination.Country != "NO" || request.Destination.PostalCode != "5003" ||
                request.Options.Service != "standard" || !request.Options.Tracked)
                throw new ArgumentException("Invalid destination or shipping options.");
            ledger.Mark("quote:" + order.Id);
            return new(order.Id, 40 + 15 * order.WeightKg);
        }
        return new("orders", "Nested filter, arrays, date range, sort, pagination and shipping request",
            [Tool((Func<OrderQuery, Order[]>)Search, "search_orders", "Search orders with an inclusive date range, minimum total, sort and page.", "orders"),
             Tool((Func<Shipment, Quote>)QuoteOrder, "quote_shipping", "Quote shipping for an order, destination and service options.", "shipping")],
            [new("""
                Find Norwegian orders (country NO) in paid or packed status from 2026-11-01 through 2026-11-30 inclusive,
                with total at least 1000. Use search_orders with sort field total, direction desc, offset 0, limit 10.
                Obtain a standard, tracked shipping quote to NO postal code 5003 for every matched order.
                Return the order with the lowest shipping cost as JSON: {"orderId":"...","shippingCost":0}.
                Use the tools, not assumptions.
                """, """{"orderId":"O-101","shippingCost":70}""", """
                const orders = await tools.search_orders({query:{filter:{country:"NO",statuses:["paid","packed"],period:{from:"2026-11-01",to:"2026-11-30"},minTotal:1000},sort:{field:"total",direction:"desc"},page:{offset:0,limit:10}}});
                const quotes = await Promise.all(orders.map(o => tools.quote_shipping({request:{orderId:o.id,destination:{country:"NO",postalCode:"5003"},options:{service:"standard",tracked:true}}})));
                quotes.sort((a,b)=>a.shippingCost-b.shippingCost);
                return quotes[0];
                """)], ["orders:query", "quote:O-101", "quote:O-102", "quote:O-103"], ledger);
    }

    private static BenchmarkCase Discovery()
    {
        var ledger = new CallLedger();
        string Lookup(string externalId)
        {
            ledger.Mark("ticket:" + externalId);
            return externalId == "INC-824" ? "T-41" : throw new ArgumentException("Unknown incident.");
        }
        string Owner(string ticketId)
        {
            ledger.Mark("owner:" + ticketId);
            return ticketId == "T-41" ? "team-orbit" : throw new ArgumentException("Unknown ticket.");
        }
        int Sla(string teamId, string severity)
        {
            ledger.Mark("sla:" + teamId + ":" + severity);
            return teamId == "team-orbit" && severity == "critical" ? 45 : 240;
        }
        var tools = new List<CodeModeFunctionTool>
        {
            Tool((Func<string,string>)Lookup, "incident_resolve", "Resolve an external incident reference to an internal ticket ID.", "support", true, "Incident and ticket operations"),
            Tool((Func<string,string>)Owner, "ticket_owner", "Find the owning team ID of an internal ticket.", "support", true, "Incident and ticket operations"),
            Tool((Func<string,string,int>)Sla, "team_sla", "Find the response service-level agreement in minutes for a team and severity.", "service-levels", true, "Service-level agreements")
        };
        string[] groups = ["inventory", "billing", "analytics", "marketing", "assets", "catalogue", "hr", "calendar", "warehouse", "finance"];
        for (var i = 0; i < 97; i++)
        {
            var id = i;
            var ns = groups[i % groups.Length];
            Func<string,string> decoy = key => { ledger.Mark("decoy:" + id); return "No relevant record."; };
            tools.Add(Tool(decoy, $"{ns}_lookup_{i:00}", $"Look up {ns} reference number in archive partition {i}.", ns, true, $"{ns} archive"));
        }
        return new("discovery", "100 tools; three relevant, all deferred in CodeMode", tools,
            [new("""
                A critical incident has external reference INC-824. Find the internal ticket, its owning team and
                the critical response SLA in minutes. Discover relevant tools from the available catalogue.
                Return JSON {"ticketId":"...","teamId":"...","slaMinutes":0}. Do not use unrelated tools.
                """, """{"ticketId":"T-41","teamId":"team-orbit","slaMinutes":45}""", """
                const candidates = await searchTools("resolve external incident reference");
                if (!candidates.some(x=>x.name==="incident_resolve")) throw new Error("discovery failed");
                const ticketId = await tools.incident_resolve({externalId:"INC-824"});
                const teamId = await tools.ticket_owner({ticketId});
                const slaMinutes = await tools.team_sla({teamId,severity:"critical"});
                return {ticketId,teamId,slaMinutes};
                """)], ["ticket:INC-824", "owner:T-41", "sla:team-orbit:critical"], ledger);
    }

    private static BenchmarkCase LargeResults()
    {
        var ledger = new CallLedger();
        object[] Read(string dataset)
        {
            ledger.Mark("dataset:" + dataset);
            if (dataset != "audit-november") throw new ArgumentException("Unknown dataset.");
            return Enumerable.Range(1, 160).Select(i => (object)new
            {
                id = $"E-{i:000}", severity = i % 13 == 0 ? "critical" : "info",
                region = i % 2 == 0 ? "eu" : "us", amount = i * 3,
                description = $"Synthetic audit record {i}. " + new string('x', 100)
            }).ToArray();
        }
        // Multiples of 26: 26, 52, 78, 104, 130, 156; sum = 546 * 3.
        return new("large-results", "Filter and aggregate 160 records, including irrelevant long text",
            [Tool((Func<string,object[]>)Read, "read_dataset", "Read the entire named audit dataset as an array of records.", "audit")],
            [new("""
                Read dataset audit-november. Select critical records in region eu. Return the count, sum of their amount fields,
                and their IDs in ascending order. Return JSON {"count":0,"total":0,"ids":["..."]}. Do not include record descriptions.
                """, """{"count":6,"total":1638,"ids":["E-026","E-052","E-078","E-104","E-130","E-156"]}""", """
                const rows = (await tools.read_dataset({dataset:"audit-november"})).filter(x=>x.severity==="critical" && x.region==="eu");
                return {count:rows.length,total:rows.reduce((a,b)=>a+b.amount,0),ids:rows.map(x=>x.id).sort()};
                """)], ["dataset:audit-november"], ledger);
    }

    private static BenchmarkCase Dependencies()
    {
        var ledger = new CallLedger();
        string Project(string slug) { ledger.Mark("project:" + slug); return slug == "atlas" ? "P-73" : throw new ArgumentException(); }
        string Branch(string projectId) { ledger.Mark("branch:" + projectId); return projectId == "P-73" ? "B-18" : throw new ArgumentException(); }
        string Revision(string branchId) { ledger.Mark("revision:" + branchId); return branchId == "B-18" ? "R-96" : throw new ArgumentException(); }
        object Document(string revisionId, string path)
        {
            ledger.Mark("document:" + revisionId + ":" + path);
            if (revisionId != "R-96" || path != "config/release.json") throw new ArgumentException();
            return new { version = "4.8.2", channel = "stable", approval = "approved" };
        }
        return new("dependencies", "Four sequential lookups with data-dependent arguments",
            [Tool((Func<string,string>)Project,"resolve_project","Resolve project slug to project ID.","projects"),
             Tool((Func<string,string>)Branch,"default_branch","Get default branch ID for a project.","repository"),
             Tool((Func<string,string>)Revision,"head_revision","Get current revision ID for a branch.","repository"),
             Tool((Func<string,string,object>)Document,"read_revision_file","Read structured file content for a revision and path.","repository")],
            [new("""
                Resolve project atlas, find its default branch, then its current revision.
                Read config/release.json at that revision. Return JSON {"revisionId":"...","version":"...","approval":"..."}.
                """, """{"revisionId":"R-96","version":"4.8.2","approval":"approved"}""", """
                const projectId = await tools.resolve_project({slug:"atlas"});
                const branchId = await tools.default_branch({projectId});
                const revisionId = await tools.head_revision({branchId});
                const doc = await tools.read_revision_file({revisionId,path:"config/release.json"});
                return {revisionId,version:doc.version,approval:doc.approval};
                """)], ["project:atlas","branch:P-73","revision:B-18","document:R-96:config/release.json"], ledger);
    }

    private static BenchmarkCase Parallel()
    {
        var ledger = new CallLedger();
        string[] List() { ledger.Mark("list-sensors"); return Enumerable.Range(1,24).Select(i=>$"S-{i:00}").ToArray(); }
        Task<int> Read(string sensorId, CancellationToken ct) => ledger.RunAsync("sensor:" + sensorId,
            () => int.Parse(sensorId[2..]) * 7, ct);
        return new("parallel", "24 independent asynchronous calls with 50 ms simulated I/O",
            [Tool((Func<string[]>)List,"list_sensors","List all sensor IDs.","sensors"),
             Tool((Func<string,CancellationToken,Task<int>>)Read,"read_sensor","Read one sensor's integer value.","sensors")],
            [new("""
                List all sensors, read every sensor, and return JSON {"count":0,"sum":0,"maxSensor":"...","maxValue":0}.
                Use independent calls concurrently if possible. Do not infer values without calling the tool.
                """, """{"count":24,"sum":2100,"maxSensor":"S-24","maxValue":168}""", """
                const ids = await tools.list_sensors({});
                const values = await Promise.all(ids.map(sensorId=>tools.read_sensor({sensorId})));
                const maxValue = Math.max(...values);
                return {count:ids.length,sum:values.reduce((a,b)=>a+b,0),maxSensor:ids[values.indexOf(maxValue)],maxValue};
                """)], ["list-sensors", .. Enumerable.Range(1,24).Select(i=>$"sensor:S-{i:00}")], ledger);
    }

    private static BenchmarkCase Failures()
    {
        var ledger = new CallLedger();
        string[] List() { ledger.Mark("list-nodes"); return ["N-1","N-2","N-3","N-4","N-5","N-6"]; }
        Task<int> Read(string nodeId, CancellationToken ct) => ledger.RunAsync("node:" + nodeId, () =>
        {
            if (nodeId is "N-2" or "N-5") throw new DjsHostException("Node unavailable.");
            return int.Parse(nodeId[2..]) * 10;
        }, ct);
        return new("failures", "Mixed successful and failing asynchronous tools",
            [Tool((Func<string[]>)List,"list_nodes","List all node IDs.","nodes"),
             Tool((Func<string,CancellationToken,Task<int>>)Read,"read_node","Read one node's integer value. Some nodes are unavailable.","nodes")],
            [new("""
                List nodes and try reading every node, even if some reads fail. Return JSON
                {"ok":0,"sum":0,"failed":["..."]}, where ok is the successful count, sum is the total of successful values,
                and failed contains unavailable node IDs in ascending order. Do not retry failed reads.
                """, """{"ok":4,"sum":140,"failed":["N-2","N-5"]}""", """
                const ids = await tools.list_nodes({});
                const r = await Promise.allSettled(ids.map(nodeId=>tools.read_node({nodeId})));
                return {ok:r.filter(x=>x.status==="fulfilled").length,sum:r.reduce((a,x)=>a+(x.status==="fulfilled"?x.value:0),0),failed:ids.filter((_,i)=>r[i].status==="rejected")};
                """)], ["list-nodes", .. Enumerable.Range(1,6).Select(i=>$"node:N-{i}")], ledger);
    }

    private static BenchmarkCase Session()
    {
        var ledger = new CallLedger();
        int issued = 0;
        object Read(string key)
        {
            ledger.Mark("session:" + key);
            if (key != "calibration" || Interlocked.Increment(ref issued) != 1)
                throw new DjsHostException("Calibration can be read only once.");
            return new { factor = 37, offset = 19, label = "AX-91" };
        }
        return new("session", "Two turns using a read-once value and session state",
            [Tool((Func<string,object>)Read,"read_calibration","Read a calibration record by key. It can only be read once.","calibration")],
            [new("""
                Read calibration record calibration once and retain it for the next user turn.
                Do not reveal any of its fields now. Return exactly JSON {"ready":true}.
                """, """{"ready":true}""", """
                store("calibration", await tools.read_calibration({key:"calibration"}));
                return {ready:true};
                """),
             new("""
                Use the calibration record you retained from the previous turn. Do not call read_calibration again.
                For input 12 compute factor times 12 plus offset. Return JSON {"label":"...","value":0}.
                """, """{"label":"AX-91","value":463}""", """
                const c = load("calibration");
                return {label:c.label,value:c.factor*12+c.offset};
                """)], ["session:calibration"], ledger);
    }

    public sealed record Period([property:JsonPropertyName("from")] string From, [property:JsonPropertyName("to")] string To);
    public sealed record Filter([property:JsonPropertyName("country")] string Country,
        [property:JsonPropertyName("statuses")] string[] Statuses,
        [property:JsonPropertyName("period")] Period Period, [property:JsonPropertyName("minTotal")] int MinTotal);
    public sealed record Sort([property:JsonPropertyName("field")] string Field, [property:JsonPropertyName("direction")] string Direction);
    public sealed record Page([property:JsonPropertyName("offset")] int Offset, [property:JsonPropertyName("limit")] int Limit);
    public sealed record OrderQuery([property:JsonPropertyName("filter")] Filter Filter,
        [property:JsonPropertyName("sort")] Sort Sort, [property:JsonPropertyName("page")] Page Page);
    public sealed record Destination([property:JsonPropertyName("country")] string Country,
        [property:JsonPropertyName("postalCode")] string PostalCode);
    public sealed record ShippingOptions([property:JsonPropertyName("service")] string Service, [property:JsonPropertyName("tracked")] bool Tracked);
    public sealed record Shipment([property:JsonPropertyName("orderId")] string OrderId,
        [property:JsonPropertyName("destination")] Destination Destination, [property:JsonPropertyName("options")] ShippingOptions Options);
    public sealed record Order([property:JsonPropertyName("id")] string Id, [property:JsonPropertyName("country")] string Country,
        [property:JsonPropertyName("status")] string Status, [property:JsonPropertyName("date")] string Date,
        [property:JsonPropertyName("total")] int Total, [property:JsonPropertyName("weightKg")] int WeightKg);
    public sealed record Quote([property:JsonPropertyName("orderId")] string OrderId, [property:JsonPropertyName("shippingCost")] int ShippingCost);
}
