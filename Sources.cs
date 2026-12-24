// Where the numbers come from: Windows processes, the Docker API, a collector inside WSL2.
// C# 5 only: built with the compiler that ships with Windows (see build.ps1).
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace LoadTray
{
    /// <summary>One line of the panel. Cpu is in cores (1.0 = one thread fully busy).</summary>
    class Row
    {
        public string Project = "", Tree = "", Label = "";
        public int Count = 1;
        public double Cpu;
        public long Mem;
    }

    /// <summary>One limit of a subscription plan: how much of a time window is used.</summary>
    class Limit
    {
        public string Who = "", Window = "";
        public double Percent;
        public DateTime Measured, Resets; // UTC; Resets is MinValue when unknown
        public bool Model; // a limit of a single model
    }

    class Place
    {
        public string Project = "", Tree = "";
    }

    static class Native
    {
        [DllImport("ntdll.dll")]
        public static extern int NtQuerySystemInformation(int cls, IntPtr buffer, int length, out int needed);
        [DllImport("ntdll.dll")]
        public static extern int NtQueryInformationProcess(IntPtr process, int cls, IntPtr buffer, int length, out int needed);
        [DllImport("kernel32.dll")]
        public static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")]
        public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")]
        public static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr handle);
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr handle);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr handle);
        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr handle, out Rect rect);
        [DllImport("shell32.dll")]
        public static extern IntPtr SHAppBarMessage(int message, ref AppBar data);

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        public struct AppBar
        {
            public int Size; public IntPtr Window; public int Callback, Edge;
            public int Left, Top, Right, Bottom; public IntPtr Param;
        }

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        [StructLayout(LayoutKind.Sequential)]
        public struct MemoryStatus
        {
            public int Length, Load;
            public long TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, Extended;
        }
    }

    /// <summary>Totals of the whole PC.</summary>
    class HostSource
    {
        long idle, kernel, user;
        public double CpuShare;
        public long MemTotal, MemUsed;

        public HostSource() { Native.GetSystemTimes(out idle, out kernel, out user); }

        public void Sample()
        {
            long i, k, u;
            Native.GetSystemTimes(out i, out k, out u);
            double all = (k - kernel) + (u - user);
            if (all > 0) CpuShare = Math.Max(0, Math.Min(1, 1 - (i - idle) / all));
            idle = i; kernel = k; user = u;
            var m = new Native.MemoryStatus();
            m.Length = Marshal.SizeOf(m);
            Native.GlobalMemoryStatusEx(ref m);
            MemTotal = m.TotalPhys;
            MemUsed = m.TotalPhys - m.AvailPhys;
        }
    }

    /// <summary>All Windows processes, read with a single system call.</summary>
    class WindowsSource
    {
        class Proc
        {
            public int Pid, Parent;
            public long Created, Time, Mem;
            public string Name;
            public Place Place;
            public string Label;
            public bool Resolved;
        }

        static readonly HashSet<string> Dev = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "Unity", "UnityShaderCompiler", "bee_backend", "dotnet", "MSBuild", "VBCSCompiler", "csc", "il2cpp",
            "node", "python", "claude", "codex", "cargo", "rustc", "java", "Unity.ILPP.Runner", "UnityPackageManager" };
        static readonly Regex UnityPath = new Regex("-(?:projectpath|createproject)[ =]+(?:\"([^\"]+)\"|(\\S+))", RegexOptions.IgnoreCase);
        static readonly Regex AnyPath = new Regex("[A-Za-z]:[\\\\/][^\"<>|*?\\s]+");

        Dictionary<int, Proc> known = new Dictionary<int, Proc>();
        long lastTicks = Stopwatch.GetTimestamp();
        int size = 1 << 20;
        public bool WslRunning, DockerRunning;

        public List<Row> Sample()
        {
            var list = Read();
            long ticks = Stopwatch.GetTimestamp();
            double span = Math.Max(0.05, (ticks - lastTicks) / (double)Stopwatch.Frequency);
            lastTicks = ticks;
            var next = new Dictionary<int, Proc>();
            var delta = new Dictionary<int, double>();
            foreach (var p in list)
            {
                Proc old;
                if (known.TryGetValue(p.Pid, out old) && old.Created == p.Created)
                {
                    delta[p.Pid] = (p.Time - old.Time) / 1e7 / span;
                    p.Place = old.Place; p.Label = old.Label; p.Resolved = old.Resolved;
                }
                else delta[p.Pid] = known.Count == 0 ? 0 : p.Time / 1e7 / span;
                next[p.Pid] = p;
            }
            WslRunning = list.Any(p => p.Name == "vmmemWSL" || p.Name == "vmmem");
            DockerRunning = list.Any(p => p.Name == "com.docker.backend");
            var rows = new Dictionary<string, Row>();
            foreach (var p in list)
            {
                if (p.Pid == 0 || p.Name.StartsWith("vmmem")) continue; // idle time; WSL2 is counted from inside
                Resolve(p, next, 0);
                string key = p.Place.Project + "\t" + p.Place.Tree + "\t" + p.Label;
                Row r;
                if (!rows.TryGetValue(key, out r))
                {
                    r = new Row { Project = p.Place.Project, Tree = p.Place.Tree, Label = p.Label, Count = 0 };
                    rows[key] = r;
                }
                r.Count++;
                r.Cpu += Math.Max(0, delta[p.Pid]);
                r.Mem += p.Mem;
            }
            known = next;
            return rows.Values.ToList();
        }

        void Resolve(Proc p, Dictionary<int, Proc> all, int depth)
        {
            if (p.Resolved) return;
            p.Resolved = true;
            p.Place = new Place();
            p.Label = p.Name;
            string command = Dev.Contains(p.Name) ? CommandLine(p.Pid) : "";
            p.Label = Labels.Windows(p.Name, command);
            var m = UnityPath.Match(command);
            if (m.Success) p.Place = Projects.Find(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, true);
            else
                foreach (Match path in AnyPath.Matches(command))
                {
                    p.Place = Projects.Find(path.Value, false);
                    if (p.Place.Project != "") break;
                }
            Proc parent;
            // The parent must be older than the child: Windows reuses process ids.
            if (p.Place.Project == "" && depth < 20 && all.TryGetValue(p.Parent, out parent) && parent.Created <= p.Created && parent != p)
            {
                Resolve(parent, all, depth + 1);
                p.Place = parent.Place;
            }
        }

        List<Proc> Read()
        {
            while (true)
            {
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    int needed;
                    int status = Native.NtQuerySystemInformation(5, buffer, size, out needed);
                    if (status == unchecked((int)0xC0000004)) { size = needed + (1 << 18); continue; }
                    if (status != 0) return new List<Proc>();
                    var list = new List<Proc>();
                    IntPtr at = buffer;
                    while (true) // SYSTEM_PROCESS_INFORMATION, 64-bit offsets
                    {
                        int length = (ushort)Marshal.ReadInt16(at, 56);
                        IntPtr text = Marshal.ReadIntPtr(at, 64);
                        string name = text == IntPtr.Zero ? "Idle" : Marshal.PtrToStringUni(text, length / 2);
                        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
                        list.Add(new Proc {
                            Mem = Marshal.ReadInt64(at, 8),
                            Created = Marshal.ReadInt64(at, 32),
                            Time = Marshal.ReadInt64(at, 40) + Marshal.ReadInt64(at, 48),
                            Name = name,
                            Pid = (int)Marshal.ReadInt64(at, 80),
                            Parent = (int)Marshal.ReadInt64(at, 88) });
                        int step = Marshal.ReadInt32(at);
                        if (step == 0) return list;
                        at = IntPtr.Add(at, step);
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }

        static string CommandLine(int pid)
        {
            IntPtr h = Native.OpenProcess(0x1000, false, pid); // query limited information
            if (h == IntPtr.Zero) return "";
            IntPtr buffer = Marshal.AllocHGlobal(70000);
            try
            {
                int needed;
                if (Native.NtQueryInformationProcess(h, 60, buffer, 70000, out needed) != 0) return "";
                return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, 8), (ushort)Marshal.ReadInt16(buffer) / 2);
            }
            finally { Marshal.FreeHGlobal(buffer); Native.CloseHandle(h); }
        }
    }

    /// <summary>Which project a Windows path belongs to.</summary>
    static class Projects
    {
        static readonly Dictionary<string, Place> cache = new Dictionary<string, Place>(StringComparer.OrdinalIgnoreCase);

        public static Place Find(string path, bool unity)
        {
            path = path.Replace('/', '\\').TrimEnd('\\');
            Place found;
            if (cache.TryGetValue(path, out found)) return found;
            found = new Place();
            if (unity) found.Project = Path.GetFileName(path);
            else if (path.IndexOf("\\Program Files", StringComparison.OrdinalIgnoreCase) < 0
                && path.IndexOf("\\AppData\\", StringComparison.OrdinalIgnoreCase) < 0
                && path.IndexOf("\\.claude\\", StringComparison.OrdinalIgnoreCase) < 0)
                try { Walk(path, found); } catch (Exception) { }
            if (cache.Count > 2000) cache.Clear();
            cache[path] = found;
            return found;
        }

        static void Walk(string path, Place found)
        {
            for (string d = path; d != null && d.Length > 3; d = Path.GetDirectoryName(d))
            {
                string git = Path.Combine(d, ".git");
                if (Directory.Exists(git) || (Directory.Exists(Path.Combine(d, "Assets")) && Directory.Exists(Path.Combine(d, "ProjectSettings"))))
                {
                    found.Project = Path.GetFileName(d);
                    return;
                }
                if (!File.Exists(git)) continue;
                string target = File.ReadAllText(git).Trim().Replace("gitdir: ", "").Replace('/', '\\');
                int at = target.IndexOf("\\.git\\worktrees\\", StringComparison.OrdinalIgnoreCase);
                found.Project = Path.GetFileName(at > 0 ? target.Substring(0, at) : d);
                if (at > 0) found.Tree = Path.GetFileName(d);
                return;
            }
        }
    }

    static class Labels
    {
        public static string Windows(string name, string command)
        {
            switch (name.ToLowerInvariant())
            {
                case "unity": return command.IndexOf("AssetImportWorker", StringComparison.OrdinalIgnoreCase) >= 0 ? "Unity, asset import" : "Unity";
                case "unityshadercompiler": return "Unity, shaders";
                case "bee_backend": case "dotnet": case "msbuild": case "vbcscompiler": case "csc":
                case "unity.ilpp.runner": case "il2cpp": return "C# build";
                case "code": return "VS Code";
                case "msmpeng": return "Windows Defender";
                case "com.docker.backend": return "Docker Desktop";
                default: return name;
            }
        }

        public static string Linux(string name)
        {
            switch (name)
            {
                case "vitest": case "jest": case "playwright": return char.ToUpper(name[0]) + name.Substring(1) + " (tests)";
                case "claude": return "Claude Code";
                case "vscode": return "VS Code (WSL2)";
                case "eslint": return "ESLint";
                case "tsc": return "TypeScript";
                case "next": return "Next.js";
                default: return name;
            }
        }

        public static string Image(string image, string name)
        {
            string s = image.Split('@')[0];
            s = s.Substring(s.LastIndexOf('/') + 1).Split(':')[0];
            if (s == "" || s.StartsWith("sha256")) s = name;
            return char.ToUpper(s[0]) + s.Substring(1) + " (container)";
        }
    }

    /// <summary>Running containers, asked from the Docker API over its Windows pipe.</summary>
    class DockerSource
    {
        class Usage { public double Nano; public long At; }

        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 1 << 26 };
        Dictionary<string, Usage> before = new Dictionary<string, Usage>();

        /// <summary>resolve maps a Linux folder to its project, or gives null when it is not known (yet).</summary>
        public List<Row> Sample(Func<string, Place> resolve)
        {
            var rows = new List<Row>();
            var next = new Dictionary<string, Usage>();
            foreach (Dictionary<string, object> c in (IEnumerable)json.DeserializeObject(Get("/containers/json")))
            {
                string id = (string)c["Id"];
                Dictionary<string, object> stats;
                try { stats = (Dictionary<string, object>)json.DeserializeObject(Get("/containers/" + id + "/stats?stream=false&one-shot=true")); }
                catch (Exception) { continue; } // it ended between the two questions
                var now = new Usage { Nano = Number(stats, "cpu_stats", "cpu_usage", "total_usage"), At = Stopwatch.GetTimestamp() };
                next[id] = now;
                Usage old;
                double cpu = 0;
                if (before.TryGetValue(id, out old))
                    cpu = Math.Max(0, now.Nano - old.Nano) / 1e9 / Math.Max(0.05, (now.At - old.At) / (double)Stopwatch.Frequency);
                double cache = Number(stats, "memory_stats", "stats", "inactive_file");
                if (cache == 0) cache = Number(stats, "memory_stats", "stats", "total_inactive_file");
                var labels = c["Labels"] as Dictionary<string, object> ?? new Dictionary<string, object>();
                object folder, compose;
                labels.TryGetValue("com.docker.compose.project.working_dir", out folder);
                labels.TryGetValue("com.docker.compose.project", out compose);
                Place place = new Place();
                if (folder != null)
                {
                    string f = (string)folder;
                    place = f.StartsWith("/") ? resolve(f) : Projects.Find(f, false);
                    if (place == null || place.Project == "") place = new Place { Project = (string)compose ?? "" };
                }
                string name = ((object[])c["Names"]).Select(n => ((string)n).TrimStart('/')).FirstOrDefault() ?? id.Substring(0, 12);
                rows.Add(new Row { Project = place.Project, Tree = place.Tree, Label = Labels.Image((string)c["Image"], name),
                    Cpu = cpu, Mem = (long)Math.Max(0, Number(stats, "memory_stats", "usage") - cache) });
            }
            before = next;
            return rows;
        }

        static double Number(object node, params string[] path)
        {
            foreach (string key in path)
            {
                var d = node as Dictionary<string, object>;
                if (d == null || !d.TryGetValue(key, out node)) return 0;
            }
            return node == null ? 0 : Convert.ToDouble(node, CultureInfo.InvariantCulture);
        }

        static string Get(string path)
        {
            using (var pipe = new NamedPipeClientStream(".", "docker_engine", PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                pipe.Connect(500);
                byte[] ask = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.0\r\nHost: docker\r\n\r\n");
                pipe.Write(ask, 0, ask.Length);
                var all = new MemoryStream();
                var part = new byte[32768];
                while (true)
                {
                    var read = pipe.ReadAsync(part, 0, part.Length);
                    if (!read.Wait(3000)) throw new TimeoutException();
                    if (read.Result == 0) break;
                    all.Write(part, 0, read.Result);
                }
                string answer = Encoding.UTF8.GetString(all.ToArray());
                int body = answer.IndexOf("\r\n\r\n");
                if (body < 0 || answer.IndexOf(" 200 ") != 8) throw new IOException("Docker: " + path);
                return answer.Substring(body + 4);
            }
        }
    }

    static class Limits
    {
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>Claude names its window ("session", "week (all models)"), Codex gives its length in minutes.</summary>
        public static Limit Make(string who, double measured, string window, double percent, double resets)
        {
            var l = new Limit { Who = who == "claude" ? "Claude" : "Codex", Percent = percent, Measured = Epoch.AddSeconds(measured) };
            if (resets > 0) l.Resets = Epoch.AddSeconds(resets);
            int minutes;
            if (int.TryParse(window, out minutes))
                l.Window = minutes == 10080 ? "week" : minutes >= 2880 ? minutes / 1440 + " days" : minutes >= 60 ? minutes / 60 + " hours" : "";
            else if (window.StartsWith("session")) l.Window = "5 hours";
            else
            {
                l.Window = "week";
                int at = window.IndexOf('(');
                string model = at < 0 ? "" : window.Substring(at + 1).TrimEnd(')');
                if (model != "" && model != "all models") { l.Window += ", " + model; l.Model = true; }
            }
            return l;
        }

        public static double Seconds(DateTime utc) { return (utc - Epoch).TotalSeconds; }
    }

    /// <summary>The limits Codex for Windows was told, taken from the end of its latest session logs.</summary>
    class CodexSource
    {
        readonly string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex\\sessions");
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 1 << 26 };
        DateTime next = DateTime.MinValue;
        List<Limit> last = new List<Limit>();

        public List<Limit> Read()
        {
            if (DateTime.UtcNow < next) return last;
            next = DateTime.UtcNow.AddSeconds(60);
            if (!Directory.Exists(folder)) return last;
            double best = 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.jsonl", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).Take(5))
                foreach (string line in Tail(file.FullName).Split('\n').Reverse())
                {
                    if (line.IndexOf("\"rate_limits\":{\"limit_id\":\"codex\",", StringComparison.Ordinal) < 0) continue;
                    try
                    {
                        var e = (Dictionary<string, object>)json.DeserializeObject(line);
                        double at = Limits.Seconds(DateTime.Parse((string)e["timestamp"], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
                        if (at <= best) break;
                        var limits = (Dictionary<string, object>)((Dictionary<string, object>)e["payload"])["rate_limits"];
                        var found = new List<Limit>();
                        foreach (string part in new[] { "primary", "secondary" })
                        {
                            object o;
                            if (!limits.TryGetValue(part, out o) || !(o is Dictionary<string, object>)) continue;
                            var w = (Dictionary<string, object>)o;
                            found.Add(Limits.Make("codex", at, Text(w, "window_minutes"), Number(w, "used_percent"), Number(w, "resets_at")));
                        }
                        best = at; last = found;
                        break;
                    }
                    catch (Exception) { } // the first line of the tail may be cut
                }
            return last;
        }

        static string Text(Dictionary<string, object> d, string key) { object o; return d.TryGetValue(key, out o) && o != null ? Convert.ToString(o, CultureInfo.InvariantCulture) : "0"; }
        static double Number(Dictionary<string, object> d, string key) { return double.Parse(Text(d, key), CultureInfo.InvariantCulture); }

        static string Tail(string path)
        {
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    f.Seek(Math.Max(0, f.Length - (1 << 18)), SeekOrigin.Begin);
                    using (var r = new StreamReader(f, Encoding.UTF8)) return r.ReadToEnd();
                }
            }
            catch (IOException) { return ""; }
        }
    }

    /// <summary>One WSL2 distribution, read by collector.py running inside it.</summary>
    class WslSource : IDisposable
    {
        public readonly string Distro;
        readonly Process process;
        readonly object gate = new object();
        readonly Dictionary<string, Place> places = new Dictionary<string, Place>();
        readonly HashSet<string> asked = new HashSet<string>();
        List<Row> building = new List<Row>(), rows = new List<Row>();
        List<string[]> buildingTasks = new List<string[]>(), tasks = new List<string[]>();
        double buildingCpu, cpu;
        long buildingUsed, used, buildingCache, cache, stamp;
        double interval;
        public volatile bool Ended;
        readonly Dictionary<string, List<Limit>> limits = new Dictionary<string, List<Limit>>();
        string claudeProblem = "";

        public WslSource(string distro, double seconds, double claudeDue)
        {
            Distro = distro;
            string code;
            using (var r = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("collector.py")))
                code = r.ReadToEnd().Replace("\r\n", "\n");
            process = new Process();
            process.StartInfo = Quiet("-d " + distro + " -e python3 -c \"import sys;exec(compile(sys.stdin.read(int(sys.stdin.readline())),'collector','exec'))\"");
            process.StartInfo.RedirectStandardInput = true;
            process.EnableRaisingEvents = true;
            process.Exited += delegate { Ended = true; };
            process.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) Line(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            Send(code.Length + "\n" + code);
            Send("C " + Math.Max(0, claudeDue).ToString("0", CultureInfo.InvariantCulture) + "\n");
            SetInterval(seconds);
        }

        /// <summary>The limits of claude or codex this distribution knows; null when it has none.</summary>
        public List<Limit> LimitsOf(string who, out string problem)
        {
            lock (gate)
            {
                List<Limit> l;
                problem = who == "claude" ? claudeProblem : "";
                return limits.TryGetValue(who, out l) && l.Count > 0 ? l.ToList() : null;
            }
        }

        public static ProcessStartInfo Quiet(string arguments)
        {
            var i = new ProcessStartInfo("wsl.exe", arguments) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
            i.EnvironmentVariables["WSL_UTF8"] = "1";
            return i;
        }

        /// <summary>Running distributions. Listing them does not start any.</summary>
        public static List<string> Running()
        {
            using (var p = Process.Start(Quiet("--list --running --quiet")))
            {
                var read = p.StandardOutput.ReadToEndAsync();
                if (!read.Wait(5000)) { p.Kill(); return new List<string>(); }
                p.WaitForExit(1000);
                if (p.HasExited && p.ExitCode != 0) return new List<string>();
                return read.Result.Split('\n').Select(l => l.Trim('\r', ' ', '\0', '\uFEFF'))
                    .Where(l => l != "" && !l.StartsWith("docker-desktop")).ToList();
            }
        }

        void Send(string text)
        {
            byte[] b = Encoding.UTF8.GetBytes(text);
            try { process.StandardInput.BaseStream.Write(b, 0, b.Length); process.StandardInput.BaseStream.Flush(); }
            catch (Exception) { Ended = true; }
        }

        public void SetInterval(double seconds)
        {
            if (interval == seconds) return;
            interval = seconds;
            Send("I " + seconds.ToString(CultureInfo.InvariantCulture) + "\n");
        }

        public Place Find(string path)
        {
            lock (gate)
            {
                Place p;
                if (places.TryGetValue(path, out p)) return p;
                if (!asked.Add(path)) return null;
            }
            Send("R " + path + "\n");
            return null;
        }

        void Line(string line)
        {
            string[] f = line.Split('\t');
            var c = CultureInfo.InvariantCulture;
            lock (gate)
                switch (f[0])
                {
                    case "S":
                        building = new List<Row>(); buildingTasks = new List<string[]>();
                        buildingCpu = double.Parse(f[1], c); buildingUsed = long.Parse(f[3]); buildingCache = long.Parse(f[4]);
                        break;
                    case "P":
                        building.Add(new Row { Project = f[1], Tree = f[2], Label = Labels.Linux(f[3]), Count = int.Parse(f[4]),
                            Cpu = double.Parse(f[5], c), Mem = long.Parse(f[6]) });
                        break;
                    case "T": buildingTasks.Add(new[] { f[1], f[2], f[3] }); break;
                    case "L0": limits[f[1]] = new List<Limit>(); if (f[1] == "claude") claudeProblem = ""; break;
                    case "L": limits[f[1]].Add(Limits.Make(f[1], double.Parse(f[2], c), f[3], double.Parse(f[4], c), double.Parse(f[5], c))); break;
                    case "LX": claudeProblem = f[2]; break;
                    case "M": places[f[1]] = new Place { Project = f[2], Tree = f[3] }; break;
                    case "E":
                        rows = building; tasks = buildingTasks; cpu = buildingCpu; used = buildingUsed; cache = buildingCache;
                        stamp = Stopwatch.GetTimestamp();
                        break;
                }
        }

        /// <summary>Adds the last sample to the snapshot; false when there is none that is recent.</summary>
        public bool AddTo(Snapshot s)
        {
            lock (gate)
            {
                if (stamp == 0 || (Stopwatch.GetTimestamp() - stamp) / (double)Stopwatch.Frequency > interval * 3 + 5) return false;
                s.Rows.AddRange(rows);
                s.Tasks.AddRange(tasks);
                // Totals are of the whole virtual machine, the same from every distribution.
                s.WslCpu = Math.Max(s.WslCpu, cpu); s.WslUsed = Math.Max(s.WslUsed, used); s.WslCache = Math.Max(s.WslCache, cache);
                return true;
            }
        }

        public void Dispose()
        {
            try { process.StandardInput.Close(); if (!process.WaitForExit(500)) process.Kill(); }
            catch (Exception) { }
            process.Dispose();
        }
    }

    class Snapshot
    {
        public double Cpu;                       // share of the whole PC, 0..1
        public long MemTotal, MemUsed;
        public double WslCpu;                    // cores
        public long WslUsed, WslCache;
        public bool WslSeen;
        public string WslNote = "", DockerNote = "";
        public List<Row> Rows = new List<Row>(); // everything that was attributed
        public List<string[]> Tasks = new List<string[]>();
        public List<Limit> Limits = new List<Limit>();
    }

    /// <summary>Puts the three sources together.</summary>
    class Sampler : IDisposable
    {
        readonly HostSource host = new HostSource();
        readonly WindowsSource windows = new WindowsSource();
        readonly DockerSource docker = new DockerSource();
        readonly Dictionary<string, WslSource> distros = new Dictionary<string, WslSource>();
        readonly Dictionary<string, DateTime> notBefore = new Dictionary<string, DateTime>();
        readonly CodexSource codexHere = new CodexSource();
        List<Limit> claude = new List<Limit>(), codex = new List<Limit>(); // kept when WSL2 falls asleep
        DateTime nextList = DateTime.MinValue, dockerAgain = DateTime.MinValue;

        public Snapshot Sample(double interval)
        {
            var s = new Snapshot();
            host.Sample();
            s.Cpu = host.CpuShare; s.MemTotal = host.MemTotal; s.MemUsed = host.MemUsed;
            s.Rows.AddRange(windows.Sample());
            try { Wsl(s, interval); } catch (Exception e) { s.WslNote = "WSL2: " + e.Message; }

            try { ReadLimits(s); } catch (Exception) { }

            double containers = 0; long containerMem = 0;
            if (windows.DockerRunning && windows.WslRunning && DateTime.UtcNow >= dockerAgain)
                try
                {
                    var rows = docker.Sample(FindLinux);
                    s.Rows.AddRange(rows);
                    containers = rows.Sum(r => r.Cpu); containerMem = rows.Sum(r => r.Mem);
                }
                catch (Exception) { s.DockerNote = "Docker is not answering"; dockerAgain = DateTime.UtcNow.AddSeconds(30); }

            if (s.WslSeen)
            {
                // What no single process explains: Docker itself, the system, processes that lived between two samples.
                double known = distroCpu + containers;
                long knownMem = distroMem + containerMem;
                s.Rows.Add(new Row { Label = "WSL2: system, Docker, short processes", Cpu = Math.Max(0, s.WslCpu - known), Mem = Math.Max(0, s.WslUsed - knownMem) });
            }
            return s;
        }

        void ReadLimits(Snapshot s)
        {
            string problem;
            codex = Newer(codex, codexHere.Read());
            foreach (var d in distros.Values)
            {
                claude = Newer(claude, d.LimitsOf("claude", out problem));
                codex = Newer(codex, d.LimitsOf("codex", out problem));
            }
            s.Limits.AddRange(claude);
            s.Limits.AddRange(codex);
        }

        static List<Limit> Newer(List<Limit> a, List<Limit> b)
        {
            return b == null || b.Count == 0 || (a.Count > 0 && a[0].Measured >= b[0].Measured) ? a : b;
        }

        double distroCpu; long distroMem;

        void Wsl(Snapshot s, double interval)
        {
            distroCpu = 0; distroMem = 0;
            var now = DateTime.UtcNow;
            foreach (var d in distros.Values.Where(d => d.Ended || !windows.WslRunning).ToList())
            {
                d.Dispose();
                distros.Remove(d.Distro);
                // Long enough for an idle WSL2 to fall asleep before we look again.
                notBefore[d.Distro] = now.AddMinutes(3);
            }
            if (!windows.WslRunning) return;
            if (now >= nextList)
            {
                nextList = now.AddSeconds(30);
                foreach (string name in WslSource.Running())
                {
                    DateTime t;
                    if (distros.ContainsKey(name) || (notBefore.TryGetValue(name, out t) && now < t)) continue;
                    distros[name] = new WslSource(name, interval, claude.Count == 0 ? 0 : 600 - (now - claude[0].Measured).TotalSeconds);
                }
            }
            int before = s.Rows.Count;
            foreach (var d in distros.Values)
            {
                d.SetInterval(interval);
                if (d.AddTo(s)) s.WslSeen = true;
            }
            foreach (var r in s.Rows.Skip(before)) { distroCpu += r.Cpu; distroMem += r.Mem; }
            if (!s.WslSeen) s.WslNote = distros.Count > 0 ? "WSL2: reading…" : "WSL2: quiet";
        }

        Place FindLinux(string path)
        {
            foreach (var d in distros.Values)
            {
                var p = d.Find(path);
                if (p != null && p.Project != "") return p;
            }
            return null;
        }

        public void Dispose()
        {
            foreach (var d in distros.Values) d.Dispose();
            distros.Clear();
        }
    }
}
