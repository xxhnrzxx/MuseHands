using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;

namespace MuseHands
{
    // MuseHands: a small, user-controlled desktop agent for Windows.
    // It listens ONLY for commands carrying a shared token, and only from
    // Tailscale-range IPs (100.64.0.0/10). Every command is logged to the
    // console and to hands.log. Kill switch: Ctrl+Alt+Shift+Backspace,
    // or type 'q' in this console, or close the window. Auto-stops after 3h.
    // v2 adds a scoped file channel (list/read/write/move) limited to the
    // folders in agent.json "file_roots" (default: Desktop, Downloads,
    // Documents). There is deliberately NO command/shell execution.
    static class Program
    {
        static string Token = "";
        static int Port = 47931;
        static List<string> LaunchAllow = new List<string> { "notepad.exe", "explorer.exe", "mspaint.exe", "calc.exe" };
        static List<string> FileRoots = new List<string>();
        static volatile bool Running = true;
        static DateTime StartedAt = DateTime.UtcNow;
        static StreamWriter LogFile;
        static readonly object LogLock = new object();

        static void Log(string msg)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg;
            Console.WriteLine(line);
            lock (LogLock)
            {
                try { LogFile.WriteLine(line); LogFile.Flush(); } catch { }
            }
        }

        // ---------- STA worker: all UI Automation / input runs on one STA thread ----------
        class WorkItem
        {
            public Func<object> Fn;
            public TaskCompletionSource<object> Tcs;
        }
        static BlockingCollection<WorkItem> StaQueue = new BlockingCollection<WorkItem>();
        static object StaRun(Func<object> fn)
        {
            var item = new WorkItem { Fn = fn, Tcs = new TaskCompletionSource<object>() };
            StaQueue.Add(item);
            return item.Tcs.Task.GetAwaiter().GetResult();
        }
        static void StaLoop()
        {
            while (Running)
            {
                WorkItem item;
                try { item = StaQueue.Take(); }
                catch (InvalidOperationException) { break; }
                try { item.Tcs.SetResult(item.Fn()); }
                catch (Exception ex) { item.Tcs.SetException(ex); }
            }
        }

        static int Main(string[] args)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string cfgPath = Path.Combine(baseDir, "agent.json");
            try
            {
                if (File.Exists(cfgPath))
                {
                    using (var doc = JsonDocument.Parse(File.ReadAllText(cfgPath)))
                    {
                        var r = doc.RootElement;
                        if (r.TryGetProperty("token", out var t)) Token = t.GetString() ?? "";
                        if (r.TryGetProperty("port", out var p)) Port = p.GetInt32();
                        if (r.TryGetProperty("launch_allow", out var la))
                            foreach (var e in la.EnumerateArray()) LaunchAllow.Add(e.GetString());
                        if (r.TryGetProperty("file_roots", out var fr))
                            foreach (var e in fr.EnumerateArray())
                            {
                                string expanded = ExpandRoot(e.GetString());
                                if (!string.IsNullOrEmpty(expanded)) FileRoots.Add(expanded);
                            }
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine("config read error: " + ex.Message); }
            if (FileRoots.Count == 0)
            {
                foreach (var token in new[] { "%DESKTOP%", "%DOWNLOADS%", "%DOCUMENTS%" })
                {
                    string expanded = ExpandRoot(token);
                    if (!string.IsNullOrEmpty(expanded)) FileRoots.Add(expanded);
                }
            }
            if (string.IsNullOrEmpty(Token))
            {
                Console.WriteLine("ERROR: no token in agent.json. Refusing to start.");
                Console.ReadLine();
                return 1;
            }
            LogFile = new StreamWriter(new FileStream(Path.Combine(baseDir, "hands.log"), FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };

            string fp;
            using (var sha = SHA256.Create()) fp = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Token))).Replace("-", "").Substring(0, 8);
            Log("=== MuseHands started on " + Environment.MachineName + " (user " + Environment.UserName + ") ===");
            Log("Listening on port " + Port + " - Tailscale IPs only, token fingerprint " + fp);
            Log("Kill switch: Ctrl+Alt+Shift+Backspace, or press q + Enter here. Auto-stop in 3 hours.");
            Log("File channel roots: " + string.Join(", ", FileRoots));
            foreach (var ip in GetLocalIps()) Log("Local IP: " + ip);

            var sta = new Thread(StaLoop) { IsBackground = true };
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();

            var killer = new Thread(KillWatch) { IsBackground = true };
            killer.Start();

            var server = new Thread(ServerLoop) { IsBackground = true };
            server.Start();

            while (Running)
            {
                var key = Console.ReadLine();
                if (key != null && key.Trim().ToLower() == "q") break;
                if (key == null) Thread.Sleep(500); // console closed / no stdin
            }
            Running = false;
            Log("MuseHands stopped.");
            return 0;
        }

        static string ExpandRoot(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string s = raw
                .Replace("%DESKTOP%", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory))
                .Replace("%DOCUMENTS%", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
                .Replace("%DOWNLOADS%", Path.Combine(profile, "Downloads"))
                .Replace("%USERPROFILE%", profile);
            try { return Path.GetFullPath(s.Trim()); } catch { return null; }
        }

        static List<string> GetLocalIps()
        {
            var list = new List<string>();
            try
            {
                foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()))
                    if (ip.AddressFamily == AddressFamily.InterNetwork) list.Add(ip.ToString());
            }
            catch { }
            return list;
        }

        static bool IsTailnetIp(IPAddress ip)
        {
            var b = ip.GetAddressBytes();
            // 100.64.0.0/10  => first byte 100, second byte 64..127
            return b.Length == 4 && b[0] == 100 && b[1] >= 64 && b[1] <= 127;
        }

        static bool TokenOk(string given)
        {
            if (given == null) return false;
            var a = Encoding.UTF8.GetBytes(given);
            var b = Encoding.UTF8.GetBytes(Token);
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }

        static void KillWatch()
        {
            while (Running)
            {
                bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                bool alt = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                bool shift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                bool back = (Native.GetAsyncKeyState(0x08) & 0x8000) != 0;
                if (ctrl && alt && shift && back)
                {
                    Log("Kill switch pressed by user. Stopping.");
                    Running = false;
                    Environment.Exit(0);
                }
                if ((DateTime.UtcNow - StartedAt).TotalHours > 3)
                {
                    Log("3-hour limit reached. Stopping.");
                    Running = false;
                    Environment.Exit(0);
                }
                Thread.Sleep(120);
            }
        }

        static TcpListener Listener;
        static void ServerLoop()
        {
            Listener = new TcpListener(IPAddress.Any, Port);
            Listener.Start();
            while (Running)
            {
                TcpClient client;
                try { client = Listener.AcceptTcpClient(); }
                catch { break; }
                var th = new Thread(() => HandleClient(client)) { IsBackground = true };
                th.Start();
            }
        }

        static void HandleClient(TcpClient client)
        {
            var remote = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
            try
            {
                if (!IsTailnetIp(remote))
                {
                    Log("Rejected connection from non-Tailscale IP " + remote);
                    client.Close();
                    return;
                }
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                {
                    string line;
                    while (Running && (line = reader.ReadLine()) != null)
                    {
                        string resp;
                        try { resp = Dispatch(line, remote.ToString()); }
                        catch (Exception ex) { resp = JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = false, ["error"] = ex.Message }); }
                        writer.WriteLine(resp);
                    }
                }
            }
            catch (Exception ex) { Log("client error: " + ex.Message); }
            finally { try { client.Close(); } catch { } }
        }

        static string Dispatch(string line, string fromIp)
        {
            using (var doc = JsonDocument.Parse(line))
            {
                var root = doc.RootElement;
                string token = root.TryGetProperty("token", out var tk) ? tk.GetString() : null;
                if (!TokenOk(token))
                {
                    Log("Rejected bad-token command from " + fromIp);
                    return JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = false, ["error"] = "bad token" });
                }
                string cmd = root.TryGetProperty("cmd", out var c) ? c.GetString() : "";
                Log("cmd " + cmd + " from " + fromIp);
                object result = StaRun(() => Execute(root, cmd));
                return JsonSerializer.Serialize(result);
            }
        }

        // ---------- command execution (runs on STA thread) ----------
        static List<AutomationElement> LastTree = new List<AutomationElement>();
        static IntPtr LastTreeRoot = IntPtr.Zero;

        static Dictionary<string, object> Ok(params object[] kv)
        {
            var d = new Dictionary<string, object> { ["ok"] = true };
            for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }
        static Dictionary<string, object> Err(string msg)
        {
            return new Dictionary<string, object> { ["ok"] = false, ["error"] = msg };
        }

        static string S(JsonElement root, string name, string def = null)
        {
            return root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : def;
        }
        static long L(JsonElement root, string name, long def = 0)
        {
            return root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : def;
        }
        static int I(JsonElement root, string name, int def = 0)
        {
            return (int)L(root, name, def);
        }
        static bool B(JsonElement root, string name, bool def = false)
        {
            if (!root.TryGetProperty(name, out var v)) return def;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            return def;
        }

        static object Execute(JsonElement root, string cmd)
        {
            switch (cmd)
            {
                case "ping":
                    return Ok("machine", Environment.MachineName, "user", Environment.UserName, "version", "2.0");
                case "stop":
                    Running = false;
                    ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(300); Environment.Exit(0); });
                    return Ok("stopping", true);
                case "windows":
                    return Ok("windows", ListWindows());
                case "activate":
                    return Activate(new IntPtr(L(root, "hwnd")));
                case "tree":
                    return Tree(new IntPtr(L(root, "hwnd")), I(root, "depth", 8));
                case "invoke_idx":
                    return InvokeIdx(I(root, "idx"));
                case "set_value_idx":
                    return SetValueIdx(I(root, "idx"), S(root, "text", ""));
                case "click_idx":
                    return ClickIdx(I(root, "idx"));
                case "click_xy":
                    Native.ClickAt(I(root, "x"), I(root, "y"));
                    return Ok();
                case "move_xy":
                    Native.SetCursorPos(I(root, "x"), I(root, "y"));
                    return Ok();
                case "type":
                    Native.TypeText(S(root, "text", ""));
                    return Ok();
                case "key":
                    return KeyCmd(S(root, "keys", ""));
                case "screenshot":
                    return Screenshot(new IntPtr(L(root, "hwnd")));
                case "launch":
                    return Launch(S(root, "path", ""));
                case "file_dialog":
                    return FileDialog(S(root, "path", ""));
                case "fs_roots":
                    return Ok("roots", FileRoots);
                case "fs_list":
                    return FsList(S(root, "path", ""));
                case "fs_stat":
                    return FsStat(S(root, "path", ""));
                case "fs_read":
                    return FsRead(S(root, "path", ""), L(root, "offset", 0), L(root, "length", 262144));
                case "fs_write":
                    return FsWrite(S(root, "path", ""), S(root, "base64", ""), B(root, "append", false));
                case "fs_mkdir":
                    return FsMkdir(S(root, "path", ""));
                case "fs_move":
                    return FsMove(S(root, "from", ""), S(root, "to", ""), B(root, "overwrite", false));
                default:
                    return Err("unknown cmd: " + cmd);
            }
        }

        static List<Dictionary<string, object>> ListWindows()
        {
            var list = new List<Dictionary<string, object>>();
            IntPtr fg = Native.GetForegroundWindow();
            Native.EnumWindows((h, l) =>
            {
                if (!Native.IsWindowVisible(h)) return true;
                int len = Native.GetWindowTextLength(h);
                if (len == 0) return true;
                var sb = new StringBuilder(len + 1);
                Native.GetWindowText(h, sb, sb.Capacity);
                Native.GetWindowRect(h, out var r);
                uint pid; Native.GetWindowThreadProcessId(h, out pid);
                string proc = "";
                try { proc = Process.GetProcessById((int)pid).ProcessName; } catch { }
                list.Add(new Dictionary<string, object>
                {
                    ["hwnd"] = h.ToInt64(),
                    ["title"] = sb.ToString(),
                    ["process"] = proc,
                    ["rect"] = new[] { r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top },
                    ["foreground"] = h == fg
                });
                return true;
            }, IntPtr.Zero);
            return list;
        }

        static object Activate(IntPtr h)
        {
            if (h == IntPtr.Zero) h = Native.GetForegroundWindow();
            if (Native.IsIconic(h)) Native.ShowWindow(h, 9); // SW_RESTORE
            uint foreThread = Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _);
            uint targetThread = Native.GetWindowThreadProcessId(h, out _);
            Native.AttachThreadInput(foreThread, targetThread, true);
            Native.BringWindowToTop(h);
            Native.SetForegroundWindow(h);
            Native.AttachThreadInput(foreThread, targetThread, false);
            return Ok("hwnd", h.ToInt64());
        }

        static readonly string[] PatternNames = { "Invoke", "Value", "Toggle", "ExpandCollapse", "SelectionItem", "ScrollItem", "Window", "Transform", "Text" };
        static object Tree(IntPtr h, int maxDepth)
        {
            if (h == IntPtr.Zero) h = Native.GetForegroundWindow();
            var rootEl = AutomationElement.FromHandle(h);
            if (rootEl == null) return Err("window not found");
            LastTree = new List<AutomationElement>();
            LastTreeRoot = h;
            var nodes = new List<Dictionary<string, object>>();
            var queue = new Queue<Tuple<AutomationElement, int>>();
            queue.Enqueue(Tuple.Create(rootEl, 0));
            int cap = 1200;
            while (queue.Count > 0 && nodes.Count < cap)
            {
                var item = queue.Dequeue();
                var el = item.Item1; int depth = item.Item2;
                int idx = LastTree.Count;
                LastTree.Add(el);
                var c = el.Current;
                var rect = c.BoundingRectangle;
                var pats = new List<string>();
                foreach (var pn in PatternNames)
                {
                    try
                    {
                        object p = null;
                        switch (pn)
                        {
                            case "Invoke": el.TryGetCurrentPattern(InvokePattern.Pattern, out p); break;
                            case "Value": el.TryGetCurrentPattern(ValuePattern.Pattern, out p); break;
                            case "Toggle": el.TryGetCurrentPattern(TogglePattern.Pattern, out p); break;
                            case "ExpandCollapse": el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out p); break;
                            case "SelectionItem": el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out p); break;
                            case "ScrollItem": el.TryGetCurrentPattern(ScrollItemPattern.Pattern, out p); break;
                            case "Window": el.TryGetCurrentPattern(WindowPattern.Pattern, out p); break;
                            case "Transform": el.TryGetCurrentPattern(TransformPattern.Pattern, out p); break;
                            case "Text": el.TryGetCurrentPattern(TextPattern.Pattern, out p); break;
                        }
                        if (p != null) pats.Add(pn);
                    }
                    catch { }
                }
                string value = null;
                try
                {
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)) value = ((ValuePattern)vp).Current.Value;
                }
                catch { }
                nodes.Add(new Dictionary<string, object>
                {
                    ["i"] = idx,
                    ["depth"] = depth,
                    ["name"] = c.Name ?? "",
                    ["type"] = c.ControlType.ProgrammaticName.Replace("ControlType.", ""),
                    ["aid"] = c.AutomationId ?? "",
                    ["cls"] = c.ClassName ?? "",
                    ["rect"] = new[] { (int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height },
                    ["enabled"] = c.IsEnabled,
                    ["offscreen"] = c.IsOffscreen,
                    ["patterns"] = pats,
                    ["value"] = value
                });
                if (depth < maxDepth)
                {
                    try
                    {
                        var walker = TreeWalker.ControlViewWalker;
                        var child = walker.GetFirstChild(el);
                        while (child != null)
                        {
                            queue.Enqueue(Tuple.Create(child, depth + 1));
                            child = walker.GetNextSibling(child);
                        }
                    }
                    catch { }
                }
            }
            return Ok("hwnd", h.ToInt64(), "count", nodes.Count, "nodes", nodes);
        }

        static AutomationElement ElAt(int idx)
        {
            if (idx < 0 || idx >= LastTree.Count) return null;
            return LastTree[idx];
        }

        static object InvokeIdx(int idx)
        {
            var el = ElAt(idx);
            if (el == null) return Err("bad idx (run tree first)");
            try
            {
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var ip)) { ((InvokePattern)ip).Invoke(); return Ok("method", "invoke"); }
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp)) { ((TogglePattern)tp).Toggle(); return Ok("method", "toggle"); }
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep)) { ((ExpandCollapsePattern)ep).Expand(); return Ok("method", "expand"); }
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp)) { ((SelectionItemPattern)sp).Select(); return Ok("method", "select"); }
            }
            catch (Exception ex) { return Err(ex.Message); }
            return ClickIdx(idx);
        }

        static object SetValueIdx(int idx, string text)
        {
            var el = ElAt(idx);
            if (el == null) return Err("bad idx (run tree first)");
            try
            {
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
                {
                    ((ValuePattern)vp).SetValue(text);
                    return Ok("method", "value");
                }
            }
            catch (Exception ex) { return Err(ex.Message); }
            // fallback: click into it, select all, type
            var r = ClickIdx(idx);
            Thread.Sleep(120);
            Native.KeyCombo(new ushort[] { 0x11 }, 0x41); // ctrl+a
            Native.TypeText(text);
            return Ok("method", "type-fallback");
        }

        static object ClickIdx(int idx)
        {
            var el = ElAt(idx);
            if (el == null) return Err("bad idx (run tree first)");
            var rect = el.Current.BoundingRectangle;
            if (rect.Width <= 0 || rect.Height <= 0) return Err("element has no rect");
            int x = (int)(rect.X + rect.Width / 2), y = (int)(rect.Y + rect.Height / 2);
            Native.ClickAt(x, y);
            return Ok("x", x, "y", y);
        }

        static object KeyCmd(string keys)
        {
            if (string.IsNullOrWhiteSpace(keys)) return Err("empty keys");
            var parts = keys.ToLower().Split('+');
            var mods = new List<ushort>();
            ushort main = 0;
            foreach (var p in parts)
            {
                switch (p.Trim())
                {
                    case "ctrl": case "control": mods.Add(0x11); break;
                    case "alt": mods.Add(0x12); break;
                    case "shift": mods.Add(0x10); break;
                    case "win": mods.Add(0x5B); break;
                    case "enter": case "return": main = 0x0D; break;
                    case "esc": case "escape": main = 0x1B; break;
                    case "tab": main = 0x09; break;
                    case "space": main = 0x20; break;
                    case "backspace": case "back": main = 0x08; break;
                    case "delete": case "del": main = 0x2E; break;
                    case "home": main = 0x24; break;
                    case "end": main = 0x23; break;
                    case "pageup": main = 0x21; break;
                    case "pagedown": main = 0x22; break;
                    case "up": main = 0x26; break;
                    case "down": main = 0x28; break;
                    case "left": main = 0x25; break;
                    case "right": main = 0x27; break;
                    default:
                        if (p.Length == 1) main = (ushort)(Native.VkKeyScan(p[0]) & 0xFF);
                        else if (p.StartsWith("f") && int.TryParse(p.Substring(1), out int fn) && fn >= 1 && fn <= 12) main = (ushort)(0x70 + fn - 1);
                        break;
                }
            }
            if (main == 0 && mods.Count > 0) return Err("modifier without key");
            if (main == 0) return Err("unknown key: " + keys);
            Native.KeyCombo(mods.ToArray(), main);
            return Ok();
        }

        static object Screenshot(IntPtr h)
        {
            Rectangle bounds;
            if (h != IntPtr.Zero)
            {
                Native.GetWindowRect(h, out var r);
                bounds = new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            }
            else bounds = SystemInformation.VirtualScreen;
            if (bounds.Width <= 0 || bounds.Height <= 0) return Err("bad bounds");
            using (var bmp = new Bitmap(bounds.Width, bounds.Height))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                double scale = Math.Min(1.0, 1600.0 / Math.Max(bounds.Width, bounds.Height));
                int w = (int)(bounds.Width * scale), hh = (int)(bounds.Height * scale);
                using (var small = new Bitmap(w, hh))
                using (var g2 = Graphics.FromImage(small))
                {
                    g2.DrawImage(bmp, 0, 0, w, hh);
                    using (var ms = new MemoryStream())
                    {
                        var enc = GetJpegEncoder();
                        var pars = new EncoderParameters(1);
                        pars.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 55L);
                        small.Save(ms, enc, pars);
                        return Ok("w", w, "h", hh, "base64", Convert.ToBase64String(ms.ToArray()));
                    }
                }
            }
        }

        static ImageCodecInfo GetJpegEncoder()
        {
            foreach (var e in ImageCodecInfo.GetImageEncoders())
                if (e.FormatID == ImageFormat.Jpeg.Guid) return e;
            return null;
        }

        static object Launch(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return Err("empty path");
            string name = Path.GetFileName(path).ToLower();
            bool allowed = false;
            foreach (var a in LaunchAllow) if (a.ToLower() == name) { allowed = true; break; }
            if (!allowed) return Err("not in launch allowlist: " + name);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return Ok("launched", path);
        }

        // ---------- scoped file channel (v2): list/read/write/move inside FileRoots only ----------
        static readonly string[] DenySegments = { ".ssh", ".aws", ".gnupg", ".azure", ".kube" };
        static readonly string[] DenyFiles = { "agent.json", "id_rsa", "id_ed25519", "id_ecdsa", "id_dsa" };

        // Returns the canonical full path when it sits inside an allowed root, else null.
        static string FsResolve(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string full;
            try { full = Path.GetFullPath(raw.Trim()); } catch { return null; }
            string name = Path.GetFileName(full).ToLower();
            foreach (var f in DenyFiles) if (name == f) return null;
            foreach (var seg in full.Split(new[] { '\\', '/' }))
                foreach (var d in DenySegments)
                    if (seg.Equals(d, StringComparison.OrdinalIgnoreCase)) return null;
            foreach (var rootPath in FileRoots)
            {
                string r = rootPath.TrimEnd('\\', '/');
                if (full.Equals(r, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase))
                    return full;
            }
            return null;
        }

        static object FsList(string raw)
        {
            string full = FsResolve(raw);
            if (full == null) return Err("path outside file roots (or denied): " + raw);
            if (!Directory.Exists(full)) return Err("not a directory: " + full);
            var entries = new List<Dictionary<string, object>>();
            try
            {
                foreach (var e in new DirectoryInfo(full).EnumerateFileSystemInfos())
                {
                    bool isDir = (e.Attributes & FileAttributes.Directory) != 0;
                    entries.Add(new Dictionary<string, object>
                    {
                        ["name"] = e.Name,
                        ["dir"] = isDir,
                        ["size"] = isDir ? 0L : ((FileInfo)e).Length,
                        ["mtime"] = new DateTimeOffset(e.LastWriteTimeUtc).ToUnixTimeSeconds()
                    });
                    if (entries.Count >= 500) break;
                }
            }
            catch (Exception ex) { return Err(ex.Message); }
            return Ok("path", full, "entries", entries);
        }

        static object FsStat(string raw)
        {
            string full = FsResolve(raw);
            if (full == null) return Err("path outside file roots (or denied): " + raw);
            bool isDir = Directory.Exists(full);
            bool isFile = File.Exists(full);
            if (!isDir && !isFile) return Ok("path", full, "exists", false);
            var d = Ok("path", full, "exists", true, "dir", isDir);
            if (isFile)
            {
                var fi = new FileInfo(full);
                d["size"] = fi.Length;
                d["mtime"] = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
            }
            return d;
        }

        static object FsRead(string raw, long offset, long length)
        {
            string full = FsResolve(raw);
            if (full == null) return Err("path outside file roots (or denied): " + raw);
            if (!File.Exists(full)) return Err("file not found: " + full);
            if (offset < 0) offset = 0;
            if (length <= 0 || length > 262144) length = 262144;
            try
            {
                using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long size = fs.Length;
                    if (offset > size) offset = size;
                    fs.Seek(offset, SeekOrigin.Begin);
                    int want = (int)Math.Min(length, size - offset);
                    var buf = new byte[want];
                    int read = 0;
                    while (read < want)
                    {
                        int n = fs.Read(buf, read, want - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read < want) Array.Resize(ref buf, read);
                    return Ok("path", full, "size", size, "offset", offset, "eof", offset + read >= size, "base64", Convert.ToBase64String(buf));
                }
            }
            catch (Exception ex) { return Err(ex.Message); }
        }

        static object FsWrite(string raw, string base64, bool append)
        {
            string full = FsResolve(raw);
            if (full == null) return Err("path outside file roots (or denied): " + raw);
            byte[] data;
            try { data = Convert.FromBase64String(base64 ?? ""); } catch { return Err("bad base64"); }
            if (data.Length > 1048576) return Err("chunk too large (max 1MB)");
            try
            {
                string dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                using (var fs = new FileStream(full, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read))
                    fs.Write(data, 0, data.Length);
                return Ok("path", full, "size", new FileInfo(full).Length);
            }
            catch (Exception ex) { return Err(ex.Message); }
        }

        static object FsMkdir(string raw)
        {
            string full = FsResolve(raw);
            if (full == null) return Err("path outside file roots (or denied): " + raw);
            try { Directory.CreateDirectory(full); return Ok("path", full); }
            catch (Exception ex) { return Err(ex.Message); }
        }

        static object FsMove(string rawFrom, string rawTo, bool overwrite)
        {
            string from = FsResolve(rawFrom);
            string to = FsResolve(rawTo);
            if (from == null) return Err("source outside file roots (or denied): " + rawFrom);
            if (to == null) return Err("destination outside file roots (or denied): " + rawTo);
            try
            {
                string dir = Path.GetDirectoryName(to);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(from)) File.Move(from, to, overwrite);
                else if (Directory.Exists(from))
                {
                    if (Directory.Exists(to) || File.Exists(to))
                    {
                        if (!overwrite) return Err("destination exists");
                        Directory.Delete(to, true);
                    }
                    Directory.Move(from, to);
                }
                else return Err("source not found: " + from);
                return Ok("from", from, "to", to);
            }
            catch (Exception ex) { return Err(ex.Message); }
        }

        // The money command: fill the Windows file-open dialog with a full path and confirm.
        static object FileDialog(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return Err("empty path");
            // find a #32770 dialog window
            IntPtr dlg = IntPtr.Zero;
            Native.EnumWindows((h, l) =>
            {
                var cls = new StringBuilder(64);
                Native.GetClassName(h, cls, 64);
                if (cls.ToString() == "#32770" && Native.IsWindowVisible(h)) { dlg = h; return false; }
                return true;
            }, IntPtr.Zero);
            if (dlg == IntPtr.Zero) return Err("no file dialog (#32770) found");
            Activate(dlg);
            Thread.Sleep(150);
            var treeRes = (Dictionary<string, object>)Tree(dlg, 10);
            var nodes = (List<Dictionary<string, object>>)treeRes["nodes"];
            int editIdx = -1, openIdx = -1;
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                string type = (string)n["type"]; string aid = (string)n["aid"]; string name = (string)n["name"];
                if (editIdx < 0 && (type == "Edit" || type == "ComboBox") && aid != "41477") editIdx = i;
                if (type == "Button" && (aid == "1" || name.Contains("打开") || name.StartsWith("Open"))) openIdx = i;
            }
            var steps = new List<string>();
            if (editIdx >= 0)
            {
                var r = (Dictionary<string, object>)SetValueIdx(editIdx, path);
                steps.Add("set filename via " + (r.ContainsKey("method") ? r["method"] : r["error"]));
            }
            else
            {
                Native.TypeText(path);
                steps.Add("typed path (no edit control found)");
            }
            Thread.Sleep(150);
            if (openIdx >= 0)
            {
                var r = (Dictionary<string, object>)InvokeIdx(openIdx);
                steps.Add("confirm via " + (r.ContainsKey("method") ? r["method"] : "click"));
            }
            else
            {
                Native.KeyCombo(new ushort[0], 0x0D);
                steps.Add("confirm via Enter");
            }
            return Ok("steps", steps);
        }
    }

    static class Native
    {
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] public static extern int GetClassName(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
        [DllImport("user32.dll")] public static extern short VkKeyScan(char ch);
        public delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct INPUT { public uint type; public InputUnion U; }
        [StructLayout(LayoutKind.Explicit)]
        struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public UIntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public UIntPtr dwExtraInfo; }
        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);

        const uint INPUT_KEYBOARD = 1;
        const uint KEYEVENTF_KEYUP = 0x0002;
        const uint KEYEVENTF_UNICODE = 0x0004;
        const uint KEYEVENTF_SCANCODE = 0x0008;

        public static void ClickAt(int x, int y)
        {
            SetCursorPos(x, y);
            Thread.Sleep(60);
            mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // left down
            Thread.Sleep(50);
            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // left up
        }

        public static void KeyCombo(ushort[] mods, ushort main)
        {
            var inputs = new List<INPUT>();
            foreach (var m in mods) inputs.Add(KeyInput(m, false));
            inputs.Add(KeyInput(main, false));
            inputs.Add(KeyInput(main, true));
            for (int i = mods.Length - 1; i >= 0; i--) inputs.Add(KeyInput(mods[i], true));
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
        }

        static INPUT KeyInput(ushort vk, bool up)
        {
            return new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0 } } };
        }

        public static void TypeText(string text)
        {
            foreach (char ch in text)
            {
                if (ch == '\n') { KeyCombo(new ushort[0], 0x0D); continue; }
                var down = new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE } } };
                var up = new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } };
                SendInput(2, new[] { down, up }, Marshal.SizeOf(typeof(INPUT)));
                Thread.Sleep(8);
            }
        }
    }
}
