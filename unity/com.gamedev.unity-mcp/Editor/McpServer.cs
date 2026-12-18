// Streamable-HTTP MCP transport for the Unity Editor (docs/bridge-spec.md).
//
// A small HTTP/1.1 server on a background thread accepts requests; each MCP
// request becomes a Job on a queue that the main thread drains from
// EditorApplication.update. Unity's API is main-thread only. The HTTP thread
// waits for the job. initialize, ping, tools/list and get_app_info are answered
// on the HTTP thread (get_app_info from a snapshot the main thread refreshes), so
// status checks work while the main thread is busy. A call the main thread does not
// pick up within the pickup timeout is answered "Unity is busy" and never run.
// A call still running after the reply window (45 s, below MCP clients' ~60 s
// timeout) is handed off as a job: the client gets a job id, Unity keeps working,
// and get_job returns the kept result. An identical call sent while one is still
// in flight joins it instead of running twice.
// Before a domain reload (script compile, entering play
// mode) the listener is closed and every waiting job is answered, then the
// server starts again from [InitializeOnLoad] after the reload.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace UnityMcp
{
    [InitializeOnLoad]
    public static class McpServer
    {
        public const int DefaultPort = 9104;
        public const int LastAutoPort = 9119; // a second editor takes the next free port up to here
        const string BoundPortKey = "UnityMcp.BoundPort";
        const double DefaultPickupTimeoutS = 30;
        const double DefaultReplyAfterS = 45;
        const double MaxJobWaitS = 50;
        const int KeepJobs = 30;
        const string JobsKey = "UnityMcp.Jobs";
        const string JobIdKey = "UnityMcp.NextJobId";
        const double SnapshotIntervalS = 0.5;
        const double BusyAfterS = 2;
        const int MaxBodyBytes = 32 * 1024 * 1024;
        const string Log = "[Unity MCP]";

        sealed class Job
        {
            public Dictionary<string, object> Payload;
            public Dictionary<string, object> Response;
            public Pending Pending;
            public int JobId;   // 0 until handed off to the client as a job
            public string Tool;
            public string Key;  // tool + arguments, for joining identical in-flight calls
            public long StartedUtc, FinishedUtc;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim Picked = new ManualResetEventSlim(false);
            int state; // 0 queued, 1 taken by the main thread, 2 cancelled by the HTTP thread

            public bool TryTake() => Interlocked.CompareExchange(ref state, 1, 0) == 0;
            public bool TryCancel() => Interlocked.CompareExchange(ref state, 2, 0) == 0;

            public void Finish(Dictionary<string, object> response)
            {
                if (Done.IsSet) return;
                Response = response;
                FinishedUtc = DateTime.UtcNow.Ticks;
                if (Key != null)
                    ((ICollection<KeyValuePair<string, Job>>)InFlight).Remove(new KeyValuePair<string, Job>(Key, this));
                Done.Set();
                Picked.Set();
            }
        }

        static readonly ConcurrentQueue<Job> Queue = new ConcurrentQueue<Job>();
        static readonly ConcurrentDictionary<string, Job> InFlight = new ConcurrentDictionary<string, Job>();
        static readonly ConcurrentDictionary<int, Job> Jobs = new ConcurrentDictionary<int, Job>();
        // Results of jobs from before the last domain reload: id -> {tool, result | error}.
        static readonly ConcurrentDictionary<int, Dictionary<string, object>> RestoredJobs =
            new ConcurrentDictionary<int, Dictionary<string, object>>();
        static int lastJobId;
        static readonly List<Job> Waiting = new List<Job>(); // main thread only
        static readonly object Gate = new object();
        static TcpListener listener;
        static Thread acceptThread;
        static int port;
        static volatile bool running;
        static bool hooked;

        // Status shared with HTTP threads. Written on the main thread only.
        static long lastTickUtc;                            // DateTime.UtcNow.Ticks of the last Pump
        static long runningSinceUtc;
        static volatile string runningTool;                 // tool the main thread is running right now
        static volatile Dictionary<string, object> appInfo; // get_app_info snapshot, never mutated once published
        static double nextSnapshotAt;

        public static bool IsRunning => running;
        public static int Port => port;

        static McpServer()
        {
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeReload;
            EditorApplication.quitting += Stop;
            RestoreJobs();
            // Start right here: delayCall registered during a cold editor start can be
            // dropped. Opening a socket is safe on the loading thread; tool calls
            // still run later from EditorApplication.update.
            if (Application.isBatchMode && SessionState.GetBool(Batch.ServeKey, false))
                Start(SessionState.GetInt(Batch.PortKey, 0)); // batch server restarting after a reload
            else if (ShouldAutostart()) Start();
        }

        static bool ShouldAutostart()
        {
            var env = Environment.GetEnvironmentVariable("UNITY_MCP_AUTOSTART");
            if (env == "0") return false;
            if (env == "1") return true;
            // Batch mode only serves when asked (CI builds must not grab the port):
            // -executeMethod UnityMcp.Batch.Serve sets this flag for later reloads.
            if (Application.isBatchMode) return false;
            return EditorPrefs.GetBool("UnityMcp.Autostart", true);
        }

        public static int ConfiguredPort()
        {
            var env = Environment.GetEnvironmentVariable("UNITY_MCP_PORT");
            return int.TryParse(env, out var p) && p > 0 ? p : DefaultPort;
        }

        // ---------- lifecycle ----------

        public static bool Start(int requestedPort = 0)
        {
            lock (Gate)
            {
                if (running) return true;
                // Candidates: an explicit port only; otherwise the port this editor had before the
                // domain reload, then 9104 (or UNITY_MCP_PORT), then the next free one up to 9119
                // unless UNITY_MCP_PORT pins it. Clients find the port in Library/UnityMcp/server.json.
                var candidates = new List<int>();
                int first = ConfiguredPort();
                if (requestedPort > 0) candidates.Add(requestedPort);
                else
                {
                    int previous = SessionState.GetInt(BoundPortKey, 0);
                    if (previous > 0) candidates.Add(previous);
                    candidates.Add(first);
                    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("UNITY_MCP_PORT")))
                        for (int q = first + 1; q <= LastAutoPort; q++) candidates.Add(q);
                }
                int p = 0;
                string lastError = null;
                foreach (var c in candidates.Distinct())
                {
                    // ReuseAddress (needed to rebind past TIME_WAIT after a domain reload) lets
                    // Mono on macOS bind a port another editor is listening on, and both then
                    // share it. So first check that nobody answers there.
                    if (SomeoneListens(c)) { lastError = $"port {c}: another server is listening"; continue; }
                    try
                    {
                        var l = new TcpListener(IPAddress.Loopback, c);
                        l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        l.Start(32);
                        listener = l;
                        p = c;
                        break;
                    }
                    catch (Exception e) { lastError = $"port {c}: {e.Message}"; }
                }
                if (p == 0)
                {
                    Debug.LogWarning($"{Log} No free port ({lastError}); server not started.");
                    return false;
                }
                if (requestedPort == 0 && p != first && p != SessionState.GetInt(BoundPortKey, 0))
                    Debug.Log($"{Log} Port {first} is held by another editor; this one uses {p}.");
                port = p;
                SessionState.SetInt(BoundPortKey, p);
                ServerFile.Write(p);
                McpTools.EnsureRegistered(); // on the main thread, so tools/list can be served off it
                running = true;
                acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "unity-mcp-http" };
                acceptThread.Start();
                if (!hooked)
                {
                    EditorApplication.update += Pump;
                    hooked = true;
                }
                Debug.Log($"{Log} Server listening on http://127.0.0.1:{p}/mcp");
                return true;
            }
        }

        public static void Stop() => StopInternal("Server stopped.", null);

        static bool SomeoneListens(int p)
        {
            try
            {
                using (var probe = new TcpClient())
                {
                    var connect = probe.BeginConnect(IPAddress.Loopback, p, null, null);
                    if (!connect.AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(300))) return false;
                    probe.EndConnect(connect);
                    return probe.Connected;
                }
            }
            catch (Exception) { return false; } // refused: free
        }

        static void OnBeforeReload()
        {
            StopInternal("Unity is reloading scripts (domain reload); retry in a few seconds.", "reload");
            SaveJobs();
        }

        // ---------- jobs ----------

        static int EnsureJobId(Job job)
        {
            lock (job)
            {
                if (job.JobId == 0)
                {
                    job.JobId = Interlocked.Increment(ref lastJobId);
                    Jobs[job.JobId] = job;
                    PruneJobs();
                }
                return job.JobId;
            }
        }

        static void PruneJobs()
        {
            var done = Jobs.Values.Where(j => j.Done.IsSet).OrderByDescending(j => j.JobId).Skip(KeepJobs).ToList();
            foreach (var j in done) Jobs.TryRemove(j.JobId, out _);
        }

        /// <summary>A finished job's outcome as {tool, result} or {tool, error}.</summary>
        static Dictionary<string, object> Outcome(Job job)
        {
            var o = new Dictionary<string, object> { ["tool"] = job.Tool };
            if (job.Response != null && job.Response.TryGetValue("result", out var r)) o["result"] = r;
            else if (job.Response != null && job.Response.TryGetValue("error", out var e) && e is Dictionary<string, object> ed)
                o["error"] = ed.TryGetValue("message", out var m) ? m : "error";
            else o["error"] = "no result";
            return o;
        }

        // Main thread, right before a domain reload: every job has an answer by now.
        static void SaveJobs()
        {
            try
            {
                var keep = new Dictionary<string, object>();
                foreach (var kv in RestoredJobs) keep[kv.Key.ToString()] = kv.Value;
                foreach (var j in Jobs.Values.Where(x => x.Done.IsSet)) keep[j.JobId.ToString()] = Outcome(j);
                var trimmed = keep.OrderByDescending(kv => int.Parse(kv.Key)).Take(KeepJobs)
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                SessionState.SetString(JobsKey, Json.Serialize(trimmed));
                SessionState.SetInt(JobIdKey, lastJobId);
            }
            catch (Exception) { /* job history is a convenience */ }
        }

        static void RestoreJobs()
        {
            lastJobId = SessionState.GetInt(JobIdKey, 0);
            try
            {
                var saved = SessionState.GetString(JobsKey, "");
                if (string.IsNullOrEmpty(saved)) return;
                foreach (var kv in Json.ParseObject(saved))
                    if (int.TryParse(kv.Key, out var id) && kv.Value is Dictionary<string, object> o) RestoredJobs[id] = o;
            }
            catch (Exception) { /* ignore a bad history */ }
        }

        static double ReplyAfterS() => EnvSeconds("UNITY_MCP_REPLY_AFTER", DefaultReplyAfterS);

        static double EnvSeconds(string name, double def)
        {
            var env = Environment.GetEnvironmentVariable(name);
            return double.TryParse(env, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : def;
        }

        static string CallKey(Dictionary<string, object> msg)
        {
            var tool = ToolName(msg);
            if (tool == null || tool == "get_job" || tool == "get_app_info") return null;
            var prms = (Dictionary<string, object>)msg["params"];
            prms.TryGetValue("arguments", out var a);
            return tool + " " + Json.Serialize(a ?? new Dictionary<string, object>());
        }

        static Dictionary<string, object> WithId(Dictionary<string, object> response, object id)
        {
            if (response == null) return null;
            var copy = new Dictionary<string, object>(response) { ["id"] = id };
            return copy;
        }

        static Dictionary<string, object> Handoff(Dictionary<string, object> msg, Job job, bool joined)
        {
            int id = EnsureJobId(job);
            double s = SecondsSince(job.StartedUtc);
            var text = (joined ? $"Joined job {id}: the same {job.Tool} call was already running. " : "") +
                       $"Still running in Unity after {s:0} s, as job {id} ({job.Tool}). Unity keeps working; nothing " +
                       $"was cancelled. Call get_job {{\"id\": {id}, \"wait_s\": 40}} for the result. Sending the same " +
                       "call again joins this job rather than running it twice.";
            if (ToolName(msg) != null) return McpProtocol.Result(msg["id"], new ToolResult().Text(text).ToJson());
            return McpProtocol.Error(msg["id"], -32000, text);
        }

        static int? IntArg(object v)
        {
            switch (v)
            {
                case long l: return (int)l;
                case double d: return (int)Math.Round(d);
                case string str when int.TryParse(str.Trim(), out var n): return n;
                default: return null;
            }
        }

        /// <summary>get_job, answered on the HTTP thread.</summary>
        static Dictionary<string, object> GetJob(Dictionary<string, object> msg)
        {
            var id = msg["id"];
            var prms = (Dictionary<string, object>)msg["params"];
            var args = prms.TryGetValue("arguments", out var a) ? a as Dictionary<string, object> : null;
            args = args ?? new Dictionary<string, object>();
            int? jid = args.TryGetValue("id", out var j) ? IntArg(j) : args.TryGetValue("job", out var j2) ? IntArg(j2) : null;
            double wait = args.TryGetValue("wait_s", out var w) && IntArg(w) is int ws ? Math.Min(Math.Max(ws, 0), MaxJobWaitS) : 0;
            if (jid == null)
            {
                var list = Jobs.Values.OrderByDescending(x => x.JobId).Take(10).Select(x => (object)new Dictionary<string, object>
                {
                    ["id"] = x.JobId, ["tool"] = x.Tool, ["status"] = x.Done.IsSet ? "finished" : "running",
                    ["seconds"] = Math.Round(x.Done.IsSet ? (x.FinishedUtc - x.StartedUtc) / (double)TimeSpan.TicksPerSecond : SecondsSince(x.StartedUtc), 1),
                }).ToList();
                return McpProtocol.Result(id, ToolResult.From(new Dictionary<string, object> { ["jobs"] = list }).ToJson());
            }
            if (Jobs.TryGetValue(jid.Value, out var job))
            {
                if (!job.Done.IsSet && wait > 0) job.Done.Wait(TimeSpan.FromSeconds(wait));
                if (!job.Done.IsSet)
                    return McpProtocol.Result(id, ToolResult.From(new Dictionary<string, object>
                    {
                        ["job"] = job.JobId, ["tool"] = job.Tool, ["status"] = "running",
                        ["running_s"] = Math.Round(SecondsSince(job.StartedUtc), 1),
                        ["main_thread"] = MainThreadStatus(),
                        ["hint"] = "Call get_job again with wait_s up to 50.",
                    }).ToJson());
                return ResultFromOutcome(id, Outcome(job));
            }
            if (RestoredJobs.TryGetValue(jid.Value, out var restored)) return ResultFromOutcome(id, restored);
            return McpProtocol.Result(id, ToolResult.Error(
                $"No job {jid}. Job results are kept for the last {KeepJobs} jobs and are lost when the editor restarts; " +
                "check the effect directly (get_app_info, get_console_logs).").ToJson());
        }

        static Dictionary<string, object> ResultFromOutcome(object id, Dictionary<string, object> o)
        {
            if (o.TryGetValue("result", out var r) && r != null) return McpProtocol.Result(id, r);
            return McpProtocol.Result(id, ToolResult.Error((o.TryGetValue("error", out var e) ? e as string : null) ?? "Job failed.").ToJson());
        }

        static void StopInternal(string message, string reason)
        {
            lock (Gate)
            {
                if (!running && listener == null) return;
                running = false;
                try { listener?.Stop(); } catch { /* ignore */ }
                listener = null;
            }
            // Answer everyone still waiting so no HTTP thread hangs across the reload.
            foreach (var job in Waiting)
            {
                var id = job.Payload.TryGetValue("id", out var i) ? i : null;
                if (reason == "reload" && job.Pending?.OnReload != null)
                    job.Finish(McpProtocol.Result(id, new ToolResult().Text(job.Pending.OnReload).ToJson()));
                else
                    job.Finish(McpProtocol.Error(id, -32000, message));
            }
            Waiting.Clear();
            while (Queue.TryDequeue(out var queued))
            {
                var id = queued.Payload.TryGetValue("id", out var i) ? i : null;
                queued.Finish(McpProtocol.Error(id, -32000, message));
            }
            if (reason != "reload")
            {
                ServerFile.Delete();
                Debug.Log($"{Log} Server stopped.");
            }
        }

        // ---------- main thread ----------

        /// <summary>Run queued jobs and poll waiting ones. Main thread only.</summary>
        public static void Pump()
        {
            Interlocked.Exchange(ref lastTickUtc, DateTime.UtcNow.Ticks);
            if (EditorApplication.timeSinceStartup >= nextSnapshotAt || appInfo == null)
            {
                nextSnapshotAt = EditorApplication.timeSinceStartup + SnapshotIntervalS;
                try { appInfo = CoreTools.AppInfo(); }
                catch (Exception) { /* keep the previous snapshot */ }
            }

            int budget = 16;
            while (budget-- > 0 && Queue.TryDequeue(out var job))
            {
                if (!job.TryTake()) continue; // the HTTP thread already answered "busy"
                job.Picked.Set();
                var id = job.Payload.TryGetValue("id", out var i) ? i : null;
                runningTool = ToolName(job.Payload) ?? (job.Payload.TryGetValue("method", out var mm) ? mm as string : null);
                Interlocked.Exchange(ref runningSinceUtc, DateTime.UtcNow.Ticks);
                try
                {
                    var response = McpProtocol.Handle(job.Payload, out var pending);
                    if (pending != null)
                    {
                        pending.StartedAt = EditorApplication.timeSinceStartup;
                        job.Pending = pending;
                        Waiting.Add(job);
                    }
                    else job.Finish(response);
                }
                catch (Exception e)
                {
                    job.Finish(McpProtocol.Error(id, -32603, "Internal error: " + e));
                }
                finally { runningTool = null; }
            }

            for (int n = Waiting.Count - 1; n >= 0; n--)
            {
                var job = Waiting[n];
                var id = job.Payload.TryGetValue("id", out var i) ? i : null;
                ToolResult result = null;
                try
                {
                    var value = job.Pending.Poll();
                    if (value != null) result = ToolResult.From(value);
                    else if (EditorApplication.timeSinceStartup - job.Pending.StartedAt > job.Pending.TimeoutSeconds)
                        result = ToolResult.Error($"Timed out after {job.Pending.TimeoutSeconds:0} s waiting for the editor.");
                }
                catch (ToolError e) { result = ToolResult.Error(e.Message); }
                catch (Exception e) { result = ToolResult.Error(e.ToString()); }
                if (result == null) continue;
                Waiting.RemoveAt(n);
                job.Finish(McpProtocol.Result(id, result.ToJson()));
            }
        }

        // ---------- status (any thread) ----------

        static string ToolName(Dictionary<string, object> payload)
        {
            if (!(payload.TryGetValue("method", out var m) && m as string == "tools/call")) return null;
            var prms = payload.TryGetValue("params", out var p) ? p as Dictionary<string, object> : null;
            return prms != null && prms.TryGetValue("name", out var n) ? n as string : null;
        }

        static double SecondsSince(long ticks) =>
            ticks == 0 ? double.PositiveInfinity : (DateTime.UtcNow.Ticks - ticks) / (double)TimeSpan.TicksPerSecond;

        static bool Flag(Dictionary<string, object> info, string key) =>
            info != null && info.TryGetValue(key, out var v) && v is bool b && b;

        /// <summary>Why the main thread is not answering, or null when it is. Safe on any thread.</summary>
        public static string BusyReason()
        {
            long tick = Interlocked.Read(ref lastTickUtc);
            if (tick == 0) return "starting up (no editor update yet)";
            double idle = SecondsSince(tick);
            var tool = runningTool;
            if (tool != null && idle >= 1)
                return $"running {tool} for {SecondsSince(Interlocked.Read(ref runningSinceUtc)):0} s";
            if (idle < BusyAfterS) return null;
            var info = appInfo;
            if (Flag(info, "is_compiling")) return $"compiling scripts (no editor update for {idle:0} s)";
            if (Flag(info, "is_updating")) return $"importing assets (no editor update for {idle:0} s)";
            return $"main thread blocked for {idle:0} s (a long operation, an import or a modal dialog)";
        }

        /// <summary>Main-thread health for get_app_info. Safe on any thread.</summary>
        public static Dictionary<string, object> MainThreadStatus()
        {
            double idle = SecondsSince(Interlocked.Read(ref lastTickUtc));
            var busy = BusyReason();
            return new Dictionary<string, object>
            {
                ["responsive"] = busy == null,
                ["busy"] = busy,
                ["last_update_s_ago"] = double.IsInfinity(idle) ? (object)null : Math.Round(idle, 1),
                ["running_tool"] = runningTool,
                ["queued_calls"] = Queue.Count,
                ["running_jobs"] = Jobs.Values.Count(j => !j.Done.IsSet),
                ["pickup_timeout_s"] = PickupTimeoutS(),
                ["reply_after_s"] = ReplyAfterS(),
            };
        }

        static double PickupTimeoutS() => EnvSeconds("UNITY_MCP_PICKUP_TIMEOUT", DefaultPickupTimeoutS);

        /// <summary>Requests answered without the main thread, or null to queue it.</summary>
        static Dictionary<string, object> FastPath(Dictionary<string, object> msg)
        {
            var id = msg["id"];
            var method = msg.TryGetValue("method", out var m) ? m as string : null;
            switch (method)
            {
                case "initialize":
                case "ping":
                    return McpProtocol.Handle(msg, out _); // no Unity API involved
                case "tools/list":
                    return McpTools.Ready ? McpProtocol.Handle(msg, out _) : null;
                case "tools/call":
                {
                    if (ToolName(msg) == "get_job") return GetJob(msg);
                    if (ToolName(msg) != "get_app_info") return null;
                    var prms = (Dictionary<string, object>)msg["params"];
                    if (prms.TryGetValue("arguments", out var a) && a is Dictionary<string, object> ad && ad.Count > 0)
                        return null; // let the main thread report the bad arguments
                    var info = appInfo;
                    if (info == null) return null;
                    var copy = new Dictionary<string, object>(info)
                    {
                        ["main_thread"] = MainThreadStatus(),
                    };
                    return McpProtocol.Result(id, ToolResult.From(copy).ToJson());
                }
            }
            return null;
        }

        static Dictionary<string, object> BusyResponse(Dictionary<string, object> msg, double waited)
        {
            var id = msg["id"];
            var reason = BusyReason() ?? $"the call was not picked up within {waited:0} s";
            var text = $"Unity is busy: {reason}. The call was not run. Retry in a few seconds; " +
                       "get_app_info answers while Unity is busy and shows main_thread.busy.";
            if (ToolName(msg) != null) return McpProtocol.Result(id, ToolResult.Error(text).ToJson());
            return McpProtocol.Error(id, -32000, text);
        }

        // ---------- HTTP (background threads) ----------

        static void AcceptLoop()
        {
            while (running)
            {
                TcpClient client;
                try { client = listener?.AcceptTcpClient(); }
                catch { break; } // listener closed
                if (client == null) break;
                ThreadPool.QueueUserWorkItem(_ => Serve(client));
            }
        }

        static void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 30000;
                    client.SendTimeout = 30000;
                    var stream = client.GetStream();
                    var req = HttpRequest.Read(stream, MaxBodyBytes);
                    if (req == null) return;
                    var (status, body) = Route(req);
                    WriteResponse(stream, status, body);
                }
                catch (Exception)
                {
                    // Client went away or sent garbage; nothing useful to send.
                }
            }
        }

        static (int, Dictionary<string, object>) Route(HttpRequest req)
        {
            if (!OriginAllowed(req.Header("origin")))
                return (403, new Dictionary<string, object> { ["error"] = "Forbidden origin." });
            if (req.Method == "GET" || req.Method == "DELETE")
                return (405, new Dictionary<string, object> { ["error"] = "Use POST for MCP requests; sessions are not used." });
            if (req.Method != "POST")
                return (405, new Dictionary<string, object> { ["error"] = "Method not allowed." });
            var path = req.Path.Split('?')[0].TrimEnd('/');
            if (path != "/mcp" && path != "")
                return (404, new Dictionary<string, object> { ["error"] = "Not found. Endpoint is /mcp." });
            var ctype = (req.Header("content-type") ?? "").Split(';')[0].Trim().ToLowerInvariant();
            if (ctype != "application/json")
                return (415, new Dictionary<string, object> { ["error"] = "Content-Type must be application/json." });
            if (req.TooLarge || req.Body == null || req.Body.Length == 0)
                return (400, McpProtocol.Error(null, -32600, "Missing or oversized body."));

            object payload;
            try { payload = Json.Parse(Encoding.UTF8.GetString(req.Body)); }
            catch (Exception) { return (400, McpProtocol.Error(null, -32700, "Parse error: invalid JSON.")); }
            if (payload is List<object>)
                return (400, McpProtocol.Error(null, -32600, "Batch requests are not supported."));
            if (!(payload is Dictionary<string, object> msg))
                return (400, McpProtocol.Error(null, -32600, "Invalid request."));
            if (!msg.ContainsKey("id")) return (202, null); // notification / client response

            var fast = FastPath(msg);
            if (fast != null) return (200, fast);

            long arrived = DateTime.UtcNow.Ticks;
            var key = CallKey(msg);
            Job job;
            bool joined = false;
            if (key != null && InFlight.TryGetValue(key, out var existing) && !existing.Done.IsSet)
            {
                job = existing; // the same call is already queued or running: wait for that one
                joined = true;
            }
            else
            {
                job = new Job { Payload = msg, Tool = ToolName(msg), Key = key, StartedUtc = arrived };
                if (key != null) InFlight[key] = job;
                Queue.Enqueue(job);
                if (!running) // stopped between accept and enqueue
                    job.Finish(McpProtocol.Error(msg["id"], -32000, "Server stopped."));
                double pickup = PickupTimeoutS();
                if (!job.Picked.Wait(TimeSpan.FromSeconds(pickup)) && job.TryCancel())
                {
                    if (key != null)
                        ((ICollection<KeyValuePair<string, Job>>)InFlight).Remove(new KeyValuePair<string, Job>(key, job));
                    return (200, BusyResponse(msg, pickup));
                }
            }
            double left = Math.Max(5, ReplyAfterS() - SecondsSince(arrived));
            if (!job.Done.Wait(TimeSpan.FromSeconds(left)))
                return (200, Handoff(msg, job, joined));
            return (200, WithId(job.Response, msg["id"]));
        }

        static bool OriginAllowed(string origin)
        {
            // Non-browser MCP clients send no Origin; browsers always do. Rejecting
            // non-local origins blocks CSRF and DNS rebinding against execute_csharp.
            if (string.IsNullOrEmpty(origin)) return true;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
            var host = uri.Host.Trim('[', ']');
            return host == "127.0.0.1" || host == "localhost" || host == "::1";
        }

        static void WriteResponse(Stream stream, int status, Dictionary<string, object> body)
        {
            var data = body != null ? Encoding.UTF8.GetBytes(Json.Serialize(body)) : Array.Empty<byte>();
            var head = new StringBuilder();
            head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(Reason(status)).Append("\r\n");
            if (body != null) head.Append("Content-Type: application/json\r\n");
            head.Append("Content-Length: ").Append(data.Length).Append("\r\n");
            head.Append("Connection: close\r\nServer: unity-mcp\r\n\r\n");
            var h = Encoding.ASCII.GetBytes(head.ToString());
            stream.Write(h, 0, h.Length);
            if (data.Length > 0) stream.Write(data, 0, data.Length);
            stream.Flush();
        }

        static string Reason(int s)
        {
            switch (s)
            {
                case 200: return "OK";
                case 202: return "Accepted";
                case 400: return "Bad Request";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 415: return "Unsupported Media Type";
                case 504: return "Gateway Timeout";
                default: return "Status";
            }
        }

        // ---------- menu ----------

        [MenuItem("Tools/MCP/Start Server")]
        static void MenuStart() => Start();

        [MenuItem("Tools/MCP/Stop Server")]
        static void MenuStop() => Stop();

        [MenuItem("Tools/MCP/Autostart", false, 20)]
        static void MenuAutostart() =>
            EditorPrefs.SetBool("UnityMcp.Autostart", !EditorPrefs.GetBool("UnityMcp.Autostart", true));

        [MenuItem("Tools/MCP/Autostart", true)]
        static bool MenuAutostartValidate()
        {
            Menu.SetChecked("Tools/MCP/Autostart", EditorPrefs.GetBool("UnityMcp.Autostart", true));
            return true;
        }
    }

    /// <summary>Just enough HTTP/1.1 request parsing for MCP clients.</summary>
    sealed class HttpRequest
    {
        public string Method, Path;
        public readonly Dictionary<string, string> Headers = new Dictionary<string, string>();
        public byte[] Body;
        public bool TooLarge;

        public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;

        public static HttpRequest Read(Stream s, int maxBody)
        {
            var headerBytes = new MemoryStream();
            uint last4 = 0;
            while (last4 != 0x0D0A0D0A) // read until \r\n\r\n
            {
                int b = s.ReadByte();
                if (b < 0) return null;
                headerBytes.WriteByte((byte)b);
                if (headerBytes.Length > 64 * 1024) return null;
                last4 = (last4 << 8) | (uint)b;
            }
            var lines = Encoding.ASCII.GetString(headerBytes.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            var req = new HttpRequest { Method = first[0].ToUpperInvariant(), Path = first[1] };
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c > 0) req.Headers[lines[i].Substring(0, c).Trim().ToLowerInvariant()] = lines[i].Substring(c + 1).Trim();
            }
            if (int.TryParse(req.Header("content-length"), out int len) && len > 0)
            {
                if (len > maxBody) { req.TooLarge = true; return req; }
                req.Body = new byte[len];
                int read = 0;
                while (read < len)
                {
                    int n = s.Read(req.Body, read, len - read);
                    if (n <= 0) return null;
                    read += n;
                }
            }
            return req;
        }
    }
}
