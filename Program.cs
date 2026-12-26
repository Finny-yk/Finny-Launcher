using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FinnyLauncher
{
    static class OfflineAccount
    {
        public static string GetOfflineUuid(string username)
        {
            string user = string.IsNullOrWhiteSpace(username) ? "Player" : username.Trim();
            byte[] data = Encoding.UTF8.GetBytes("OfflinePlayer:" + user);
            byte[] hash;
            using (MD5 md5 = MD5.Create())
            {
                hash = md5.ComputeHash(data);
            }
            // Set UUID version 3 (name-based MD5) and RFC 4122 variant
            hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
            hash[8] = (byte)((hash[8] & 0x3f) | 0x80);

            StringBuilder sb = new StringBuilder(32);
            for (int i = 0; i < hash.Length; i++)
                sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }

        public static string ApplyPlayerToCommand(string command, string username)
        {
            if (string.IsNullOrWhiteSpace(command)) return command;
            string cleanUser = string.IsNullOrWhiteSpace(username) ? "Player" : username.Trim();
            string uuid = GetOfflineUuid(cleanUser);

            string updated = Regex.Replace(
                command,
                @"(--username\s+)([^\s""]+|""[^""]*"")",
                m => m.Groups[1].Value + cleanUser,
                RegexOptions.IgnoreCase);

            updated = Regex.Replace(
                updated,
                @"(--uuid\s+)([^\s""]+|""[^""]*"")",
                m => m.Groups[1].Value + uuid,
                RegexOptions.IgnoreCase);

            // very old versions (1.0 - 1.5) take the player name as the first plain argument:
            //   ... net.minecraft.launchwrapper.Launch <name> <session> --gameDir ...
            if (!Regex.IsMatch(updated, @"--username\s", RegexOptions.IgnoreCase))
            {
                updated = Regex.Replace(
                    updated,
                    @"(\s)(?!-)([^\s""]+)(\s+[^\s""]+\s+--gameDir\b)",
                    m => m.Groups[1].Value + cleanUser + m.Groups[3].Value,
                    RegexOptions.IgnoreCase);
            }

            return updated;
        }
    }

    class McProc
    {
        public int Pid;
        public string CommandLine;
    }

    static class McDetector
    {
        public static List<McProc> Find()
        {
            List<McProc> res = new List<McProc>();
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'javaw.exe' OR Name = 'java.exe'"))
            using (ManagementObjectCollection c = s.Get())
            {
                foreach (ManagementBaseObject o in c)
                {
                    try
                    {
                        object cl = o["CommandLine"];
                        if (cl == null) continue;
                        string cmd = cl.ToString();
                        if (!LooksLikeMinecraft(cmd)) continue;
                        McProc p = new McProc();
                        p.Pid = Convert.ToInt32(o["ProcessId"]);
                        p.CommandLine = cmd;
                        res.Add(p);
                    }
                    finally { o.Dispose(); }
                }
            }
            return res;
        }

        // Every Minecraft client is started with --gameDir and --version.
        static bool LooksLikeMinecraft(string cmd)
        {
            string c = cmd.ToLowerInvariant();
            return c.Contains("--gamedir") && c.Contains("--version");
        }

        // Makes the captured command safe to store in a .bat file.
        public static string Sanitize(string cmd)
        {
            // never store the other launcher's real login token on disk
            string s = Regex.Replace(cmd, @"(--accessToken\s+)(""[^""]*""|\S+)", "${1}0", RegexOptions.IgnoreCase);
            s = s.Replace("%", "%%");
            return s.Trim();
        }

        public static string SuggestName(string cmd)
        {
            Match m = Regex.Match(cmd, @"--version\s+(""([^""]+)""|(\S+))", RegexOptions.IgnoreCase);
            string n = "Minecraft";
            if (m.Success) n = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            foreach (char ch in Path.GetInvalidFileNameChars()) n = n.Replace(ch.ToString(), "_");
            n = n.Trim();
            if (n.Length == 0) n = "Minecraft";

            string baseName = n;
            int i = 2;
            while (Store.Exists(n)) { n = baseName + " (" + i + ")"; i++; }
            return n;
        }
    }

    class McVersionInfo
    {
        public string Id;
        public string Type;
        public string Url;
    }

    class DlItem
    {
        public string Url;
        public string Path;
        public long Size;
    }

    class NativeJar
    {
        public string Path;
        public List<string> Exclude = new List<string>();
    }

    static class McInstaller
    {
        public static readonly string Root = Path.Combine(Store.BaseDir, "minecraft");

        const string ManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
        const string RuntimeUrl = "https://launchermeta.mojang.com/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json";
        const string AssetsUrl = "https://resources.download.minecraft.net/";
        const string FabricMeta = "https://meta.fabricmc.net/v2/";
        const string DefaultMemory = "-Xmx2G";

        // ---------- small JSON helpers ----------
        static string Str(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return null;
            return Convert.ToString(d[key]);
        }

        static Dictionary<string, object> Obj(Dictionary<string, object> d, string key)
        {
            return (d != null && d.ContainsKey(key)) ? d[key] as Dictionary<string, object> : null;
        }

        static ArrayList Arr(Dictionary<string, object> d, string key)
        {
            return (d != null && d.ContainsKey(key)) ? d[key] as ArrayList : null;
        }

        static long Num(Dictionary<string, object> d, string key)
        {
            string s = Str(d, key);
            long n;
            return long.TryParse(s, out n) ? n : 0;
        }

        static bool Flag(Dictionary<string, object> d, string key)
        {
            string s = Str(d, key);
            return s != null && s.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        static Dictionary<string, object> Parse(string json)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            return ser.Deserialize<Dictionary<string, object>>(json);
        }

        static WebClient Client()
        {
            WebClient wc = new WebClient();
            wc.Encoding = Encoding.UTF8;
            wc.Headers.Add("User-Agent", "FinnyLauncher/1.0 (windows-desktop)");
            return wc;
        }

        static async Task<string> GetTextAsync(string url, System.Threading.CancellationToken ct)
        {
            using (WebClient wc = Client())
            using (ct.Register(wc.CancelAsync))
            {
                return await wc.DownloadStringTaskAsync(url);
            }
        }

        // ---------- version list ----------
        public static async Task<List<McVersionInfo>> GetVersionListAsync(System.Threading.CancellationToken ct)
        {
            Dictionary<string, object> root = Parse(await GetTextAsync(ManifestUrl, ct));
            List<McVersionInfo> list = new List<McVersionInfo>();
            ArrayList vs = Arr(root, "versions");
            if (vs == null) return list;
            foreach (object o in vs)
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                if (d == null) continue;
                McVersionInfo v = new McVersionInfo();
                v.Id = Str(d, "id");
                v.Type = Str(d, "type");
                v.Url = Str(d, "url");
                if (v.Id != null && v.Url != null) list.Add(v);
            }
            return list;
        }

        // ---------- rules (which libraries / arguments apply to this PC) ----------
        static bool RulesAllow(ArrayList rules)
        {
            if (rules == null || rules.Count == 0) return true;
            bool allowed = false;
            foreach (object o in rules)
            {
                Dictionary<string, object> r = o as Dictionary<string, object>;
                if (r == null || !RuleMatches(r)) continue;
                allowed = (Str(r, "action") == "allow");
            }
            return allowed;
        }

        static bool RuleMatches(Dictionary<string, object> r)
        {
            Dictionary<string, object> os = Obj(r, "os");
            if (os != null)
            {
                string name = Str(os, "name");
                if (name != null && name != "windows") return false;
                string arch = Str(os, "arch");
                if (arch != null && arch != "x86_64" && arch != "x64" && arch != "amd64") return false;
                string ver = Str(os, "version");
                if (ver != null && !ver.StartsWith("^10")) return false;
            }
            Dictionary<string, object> feat = Obj(r, "features");
            if (feat != null)
            {
                // every optional feature (demo user, custom resolution, quick play...) is OFF
                foreach (KeyValuePair<string, object> kv in feat)
                    if (Convert.ToBoolean(kv.Value)) return false;
            }
            return true;
        }

        // ---------- arguments ----------
        static string Subst(string s, Dictionary<string, string> vars)
        {
            return Regex.Replace(s, @"\$\{(\w+)\}", delegate (Match m)
            {
                string v;
                return vars.TryGetValue(m.Groups[1].Value, out v) ? v : "";
            });
        }

        static List<string> Expand(ArrayList args, Dictionary<string, string> vars)
        {
            List<string> res = new List<string>();
            if (args == null) return res;
            foreach (object o in args)
            {
                string s = o as string;
                if (s != null) { res.Add(Subst(s, vars)); continue; }
                Dictionary<string, object> d = o as Dictionary<string, object>;
                if (d == null || !RulesAllow(Arr(d, "rules"))) continue;
                object v = d.ContainsKey("value") ? d["value"] : null;
                string vs = v as string;
                if (vs != null) { res.Add(Subst(vs, vars)); continue; }
                ArrayList va = v as ArrayList;
                if (va != null) foreach (object x in va) res.Add(Subst(Convert.ToString(x), vars));
            }
            return res;
        }

        // quotes one argument for a .bat file
        static string Q(string t)
        {
            t = (t ?? "").Replace("%", "%%");
            if (t.Length > 0 && t.IndexOfAny(new char[] { ' ', '\t', '"', '&', '^', '(', ')', '<', '>', '|' }) < 0) return t;
            int bs = 0;
            for (int i = t.Length - 1; i >= 0 && t[i] == '\\'; i--) bs++;
            return "\"" + t.Replace("\"", "\\\"") + new string('\\', bs) + "\"";
        }

        // ---------- merge "inheritsFrom" profiles (Fabric) ----------
        static Dictionary<string, object> Merge(Dictionary<string, object> parent, Dictionary<string, object> child)
        {
            Dictionary<string, object> m = new Dictionary<string, object>(parent);
            foreach (KeyValuePair<string, object> kv in child)
            {
                if (kv.Key == "libraries" || kv.Key == "arguments" || kv.Key == "inheritsFrom") continue;
                m[kv.Key] = kv.Value;
            }

            ArrayList libs = new ArrayList();
            if (Arr(child, "libraries") != null) libs.AddRange(Arr(child, "libraries"));
            if (Arr(parent, "libraries") != null) libs.AddRange(Arr(parent, "libraries"));
            m["libraries"] = libs;

            Dictionary<string, object> pa = Obj(parent, "arguments");
            Dictionary<string, object> ca = Obj(child, "arguments");
            if (pa != null || ca != null)
            {
                Dictionary<string, object> a = new Dictionary<string, object>();
                foreach (string k in new string[] { "jvm", "game" })
                {
                    ArrayList x = new ArrayList();
                    if (Arr(pa, k) != null) x.AddRange(Arr(pa, k));
                    if (Arr(ca, k) != null) x.AddRange(Arr(ca, k));
                    a[k] = x;
                }
                m["arguments"] = a;
            }
            return m;
        }

        static string MavenPath(string name)
        {
            string[] parts = (name ?? "").Split(':');
            if (parts.Length < 3) return null;
            string group = parts[0].Replace('.', '/');
            string cls = parts.Length > 3 ? "-" + parts[3] : "";
            return group + "/" + parts[1] + "/" + parts[2] + "/" + parts[1] + "-" + parts[2] + cls + ".jar";
        }

        // ---------- downloading ----------
        static bool IsDone(DlItem it)
        {
            if (!File.Exists(it.Path)) return false;
            long len = new FileInfo(it.Path).Length;
            return it.Size > 0 ? len == it.Size : len > 0;
        }

        static async Task DownloadOneAsync(DlItem it, System.Threading.CancellationToken ct)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(it.Path));
            string tmp = it.Path + ".part";
            Exception last = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using (WebClient wc = Client())
                    using (ct.Register(wc.CancelAsync))
                    {
                        await wc.DownloadFileTaskAsync(new Uri(it.Url), tmp);
                    }
                    if (File.Exists(it.Path)) File.Delete(it.Path);
                    File.Move(tmp, it.Path);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                }
                await Task.Delay(500 * (attempt + 1));   // reached only after a failed try (success returns above)
            }
            throw new IOException("Couldn't download " + it.Url + (last != null ? " (" + last.Message + ")" : ""));
        }

        static async Task DownloadAllAsync(List<DlItem> items, Action<string, double> report, System.Threading.CancellationToken ct)
        {
            List<DlItem> todo = items.Where(i => !IsDone(i)).ToList();
            if (todo.Count == 0) return;

            long total = todo.Sum(i => Math.Max(i.Size, 1L));
            long done = 0;
            int doneCount = 0;

            using (System.Threading.SemaphoreSlim gate = new System.Threading.SemaphoreSlim(8))
            {
                List<Task> tasks = new List<Task>();
                foreach (DlItem it in todo)
                {
                    DlItem item = it;
                    tasks.Add(Task.Run(async delegate
                    {
                        await gate.WaitAsync(ct);
                        try
                        {
                            await DownloadOneAsync(item, ct);
                            long d = System.Threading.Interlocked.Add(ref done, Math.Max(item.Size, 1L));
                            int c = System.Threading.Interlocked.Increment(ref doneCount);
                            report("Downloading files... " + c + " / " + todo.Count, 0.06 + 0.90 * ((double)d / total));
                        }
                        finally { gate.Release(); }
                    }));
                }
                await Task.WhenAll(tasks);
            }
        }

        // ---------- Java ----------
        static async Task<string> AddRuntimeItemsAsync(string component, List<DlItem> items, System.Threading.CancellationToken ct)
        {
            string platform = Environment.Is64BitOperatingSystem ? "windows-x64" : "windows-x86";
            Dictionary<string, object> all = Parse(await GetTextAsync(RuntimeUrl, ct));
            ArrayList comps = Arr(Obj(all, platform), component);
            if (comps == null || comps.Count == 0) return null;

            string murl = Str(Obj(comps[0] as Dictionary<string, object>, "manifest"), "url");
            if (murl == null) return null;
            Dictionary<string, object> files = Obj(Parse(await GetTextAsync(murl, ct)), "files");
            if (files == null) return null;

            string baseDir = Path.Combine(Root, "runtime", component);
            foreach (KeyValuePair<string, object> kv in files)
            {
                Dictionary<string, object> f = kv.Value as Dictionary<string, object>;
                if (f == null || Str(f, "type") != "file") continue;
                Dictionary<string, object> raw = Obj(Obj(f, "downloads"), "raw");
                if (raw == null || Str(raw, "url") == null) continue;
                DlItem it = new DlItem();
                it.Url = Str(raw, "url");
                it.Path = Path.Combine(baseDir, kv.Key.Replace('/', '\\'));
                it.Size = Num(raw, "size");
                items.Add(it);
            }
            return Path.Combine(baseDir, "bin", "javaw.exe");
        }

        static string FindSystemJava()
        {
            List<string> cands = new List<string>();
            string jh = Environment.GetEnvironmentVariable("JAVA_HOME");
            if (!string.IsNullOrEmpty(jh)) cands.Add(Path.Combine(jh, "bin", "javaw.exe"));

            foreach (string pf in new string[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)") })
            {
                if (string.IsNullOrEmpty(pf)) continue;
                foreach (string sub in new string[] { "Java", "Eclipse Adoptium", "Microsoft", "Zulu", "BellSoft", "AdoptOpenJDK" })
                {
                    string d = Path.Combine(pf, sub);
                    if (!Directory.Exists(d)) continue;
                    try
                    {
                        foreach (string j in Directory.GetDirectories(d))
                            cands.Add(Path.Combine(j, "bin", "javaw.exe"));
                    }
                    catch { }
                }
            }

            string path = Environment.GetEnvironmentVariable("PATH");
            if (path != null)
            {
                foreach (string part in path.Split(';'))
                {
                    try
                    {
                        if (part.Trim().Length > 0) cands.Add(Path.Combine(part.Trim().Trim('"'), "javaw.exe"));
                    }
                    catch { }
                }
            }
            foreach (string c in cands) if (File.Exists(c)) return c;
            return null;
        }

        // ---------- natives / legacy assets ----------
        static void ExtractNatives(List<NativeJar> jars, string dir)
        {
            Directory.CreateDirectory(dir);
            foreach (NativeJar nj in jars)
            {
                using (System.IO.Compression.ZipArchive z = System.IO.Compression.ZipFile.OpenRead(nj.Path))
                {
                    foreach (System.IO.Compression.ZipArchiveEntry e in z.Entries)
                    {
                        if (string.IsNullOrEmpty(e.Name)) continue;   // folder entry
                        string n = e.FullName.Replace('\\', '/');
                        bool skip = n.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase);
                        foreach (string ex in nj.Exclude)
                            if (n.StartsWith(ex, StringComparison.OrdinalIgnoreCase)) skip = true;
                        if (skip) continue;
                        string dest = Path.Combine(dir, e.Name);
                        if (File.Exists(dest) && new FileInfo(dest).Length == e.Length) continue;
                        System.IO.Compression.ZipFileExtensions.ExtractToFile(e, dest, true);
                    }
                }
            }
        }

        static void CopyIfMissing(string src, string dest)
        {
            if (File.Exists(dest) || !File.Exists(src)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            File.Copy(src, dest);
        }

        // ---------- the installer ----------
        // ======================= Forge / NeoForge / OptiFine =======================
        static readonly Dictionary<string, string[]> optifineBuilds = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        public static string LoaderTitle(string loader)
        {
            switch (loader)
            {
                case "forge": return "Forge";
                case "neoforge": return "NeoForge";
                case "optifine": return "OptiFine";
                case "fabric": return "Fabric";
                default: return "Vanilla";
            }
        }

        static bool IsPreBuild(string v)
        {
            string l = v.ToLowerInvariant();
            return l.Contains("pre") || l.Contains("alpha") || l.Contains("beta");
        }

        // NeoForge numbers: 21.1.77 -> Minecraft 1.21.1,  21.0.5 -> 1.21,  20.4.80-beta -> 1.20.4
        static string NeoForgeMc(string v)
        {
            string core = v;
            int dash = core.IndexOf('-');
            if (dash >= 0) core = core.Substring(0, dash);
            string[] p = core.Split('.');
            int a, b;
            if (p.Length < 2 || !int.TryParse(p[0], out a) || !int.TryParse(p[1], out b)) return null;
            return b == 0 ? "1." + a : "1." + a + "." + b;
        }

        // "HD_U_I6" -> type "HD_U", patch "I6"
        static void SplitOptiFine(string build, out string type, out string patch)
        {
            string[] tp;
            if (optifineBuilds.TryGetValue(build, out tp)) { type = tp[0]; patch = tp[1]; return; }
            Match m = Regex.Match(build, "^(.+?)_([A-Za-z]\\d.*)$");
            if (m.Success) { type = m.Groups[1].Value; patch = m.Groups[2].Value; return; }
            int i = build.LastIndexOf('_');
            type = i > 0 ? build.Substring(0, i) : build;
            patch = i > 0 ? build.Substring(i + 1) : "";
        }

        // The builds that exist for one Minecraft version, newest first.
        public static async Task<List<string>> GetLoaderVersionsAsync(string loader, string mcId, System.Threading.CancellationToken ct)
        {
            List<string> res = new List<string>();
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;

            if (loader == "forge")
            {
                string xml = await GetTextAsync("https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml", ct);
                foreach (Match m in Regex.Matches(xml, "<version>([^<]+)</version>"))
                {
                    string v = m.Groups[1].Value.Trim();
                    if (v.StartsWith(mcId + "-", StringComparison.Ordinal)) res.Add(v.Substring(mcId.Length + 1));
                }
            }
            else if (loader == "neoforge")
            {
                bool legacy = mcId == "1.20.1";   // NeoForge for 1.20.1 is still called "forge" on their maven
                string url = legacy
                    ? "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/forge"
                    : "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/neoforge";
                Dictionary<string, object> root = Parse(await GetTextAsync(url, ct));
                ArrayList vs = Arr(root, "versions");
                if (vs != null)
                {
                    foreach (object o in vs)
                    {
                        string v = Convert.ToString(o);
                        if (legacy)
                        {
                            if (v.StartsWith("1.20.1-", StringComparison.Ordinal)) res.Add(v.Substring(7));
                        }
                        else if (NeoForgeMc(v) == mcId) res.Add(v);
                    }
                }
            }
            else if (loader == "optifine")
            {
                ArrayList arr = ser.Deserialize<ArrayList>(
                    await GetTextAsync("https://bmclapi2.bangbang93.com/optifine/" + Uri.EscapeDataString(mcId), ct));
                if (arr != null)
                {
                    foreach (object o in arr)
                    {
                        Dictionary<string, object> d = o as Dictionary<string, object>;
                        string type = Str(d, "type");
                        string patch = Str(d, "patch");
                        if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(patch)) continue;
                        string disp = type + "_" + patch;
                        optifineBuilds[disp] = new string[] { type, patch };
                        res.Add(disp);
                    }
                }
            }

            res = res.Distinct().ToList();
            res.Sort(delegate (string a, string b)
            {
                bool pa = IsPreBuild(a), pb = IsPreBuild(b);
                if (pa != pb) return pa ? 1 : -1;
                return Store.Natural(b, a);
            });
            return res;
        }

        static string A(string path)
        {
            return "\"" + path + "\"";
        }

        static string Tail(string text, int lines)
        {
            List<string> l = text.Replace("\r", "").Split('\n').Where(x => x.Trim().Length > 0).ToList();
            return string.Join("\n", l.Skip(Math.Max(0, l.Count - lines)).ToArray());
        }

        static string Short(string s)
        {
            s = (s ?? "").Trim();
            return s.Length > 70 ? s.Substring(0, 70) + "..." : s;
        }

        static Dictionary<string, object> NamedLib(string name)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["name"] = name;
            return d;
        }

        // runs a program without a window and waits; kills it when cancelled
        static async Task<int> RunProcessAsync(string exe, string args, string workDir, StringBuilder log,
            Action<string> onLine, System.Threading.CancellationToken ct)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = args;
            psi.WorkingDirectory = workDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            Process p = new Process();
            p.StartInfo = psi;
            p.EnableRaisingEvents = true;
            TaskCompletionSource<int> tcs = new TaskCompletionSource<int>();
            DataReceivedEventHandler onData = delegate (object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                lock (log) { log.AppendLine(e.Data); }
                if (onLine != null) onLine(e.Data);
            };
            p.OutputDataReceived += onData;
            p.ErrorDataReceived += onData;
            p.Exited += delegate
            {
                try { tcs.TrySetResult(p.ExitCode); }
                catch { tcs.TrySetResult(-1); }
            };

            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            using (ct.Register(delegate ()
            {
                try { if (!p.HasExited) p.Kill(); }
                catch { }
                tcs.TrySetCanceled();
            }))
            {
                int code = await tcs.Task;
                try { p.WaitForExit(); }
                catch { }
                return code;
            }
        }

        // Game jar + Java first (the installers need them), then run the loader's installer.
        // Returns the loader's "profile" json (what gets merged on top of the vanilla json).
        static async Task<Dictionary<string, object>> InstallLoaderAsync(McVersionInfo mc, Dictionary<string, object> vanilla,
            string vDir, string loader, string loaderVersion, Action<string, double> report, System.Threading.CancellationToken ct)
        {
            string label = LoaderTitle(loader);
            if (string.IsNullOrEmpty(loaderVersion))
                throw new InvalidOperationException("Pick a " + label + " version first.");

            // 1) the game jar and Java
            Dictionary<string, object> client = Obj(Obj(vanilla, "downloads"), "client");
            if (client == null || Str(client, "url") == null)
                throw new InvalidOperationException("This version has no client download.");
            string mcJar = Path.Combine(vDir, mc.Id + ".jar");
            List<DlItem> pre = new List<DlItem>();
            DlItem jarItem = new DlItem();
            jarItem.Url = Str(client, "url");
            jarItem.Path = mcJar;
            jarItem.Size = Num(client, "size");
            pre.Add(jarItem);

            string component = Str(Obj(vanilla, "javaVersion"), "component") ?? "jre-legacy";
            string javaw = null;
            try { javaw = await AddRuntimeItemsAsync(component, pre, ct); }
            catch (OperationCanceledException) { throw; }
            catch { javaw = null; }

            report("Getting Java and Minecraft...", 0.02);
            await DownloadAllAsync(pre, delegate (string t, double f) { report(t, 0.02 + f * 0.2); }, ct);
            if (javaw == null || !File.Exists(javaw)) javaw = FindSystemJava();
            if (javaw == null)
                throw new InvalidOperationException("Couldn't get Java. Install Java and try again.");
            string java = Path.Combine(Path.GetDirectoryName(javaw), "java.exe");
            if (!File.Exists(java)) java = javaw;

            if (loader == "optifine")
                return await InstallOptiFineAsync(mc, vanilla, mcJar, java, loaderVersion, report, ct);

            // 2) the Forge / NeoForge installer
            string installerUrl;
            if (loader == "forge")
            {
                string fullF = mc.Id + "-" + loaderVersion;
                installerUrl = "https://maven.minecraftforge.net/net/minecraftforge/forge/" + fullF + "/forge-" + fullF + "-installer.jar";
            }
            else if (mc.Id == "1.20.1")
            {
                string fullN = "1.20.1-" + loaderVersion;
                installerUrl = "https://maven.neoforged.net/releases/net/neoforged/forge/" + fullN + "/forge-" + fullN + "-installer.jar";
            }
            else
            {
                installerUrl = "https://maven.neoforged.net/releases/net/neoforged/neoforge/" + loaderVersion + "/neoforge-" + loaderVersion + "-installer.jar";
            }

            string instJar = Path.Combine(Root, "installers", loader + "-" + mc.Id + "-" + loaderVersion + "-installer.jar");
            report("Downloading the " + label + " installer...", 0.24);
            DlItem ii = new DlItem();
            ii.Url = installerUrl;
            ii.Path = instJar;
            ii.Size = 0;
            if (!IsDone(ii)) await DownloadOneAsync(ii, ct);

            // the installers refuse to run without a launcher_profiles.json
            string profilesFile = Path.Combine(Root, "launcher_profiles.json");
            if (!File.Exists(profilesFile))
                File.WriteAllText(profilesFile, "{\"profiles\":{},\"selectedProfile\":\"\",\"clientToken\":\"\",\"launcherVersion\":{\"name\":\"1.0\",\"format\":21}}", new UTF8Encoding(false));

            string versionsDir = Path.Combine(Root, "versions");
            HashSet<string> before = new HashSet<string>(
                Directory.GetDirectories(versionsDir).Select(x => Path.GetFileName(x)), StringComparer.OrdinalIgnoreCase);
            DateTime started = DateTime.UtcNow.AddSeconds(-5);

            report("Installing " + label + " (this can take a few minutes)...", 0.3);
            StringBuilder log = new StringBuilder();
            int lines = 0;
            Action<string> onLine = delegate (string ln)
            {
                int n = System.Threading.Interlocked.Increment(ref lines);
                double f = 0.3 + 0.19 * (1.0 - 1.0 / (1.0 + n / 60.0));
                report("Installing " + label + "...  " + Short(ln), f);
            };
            int code = await RunProcessAsync(java, "-jar " + A(instJar) + " --installClient " + A(Root), Root, log, onLine, ct);
            if (code != 0)
                throw new InvalidOperationException(label + " installer failed (code " + code + ").\n" + Tail(log.ToString(), 12));

            // find the version file the installer just made
            string keyword = loader == "forge" ? "forge" : "neoforge";
            string bestJson = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (string d in Directory.GetDirectories(versionsDir))
            {
                string dn = Path.GetFileName(d);
                if (string.Equals(dn, mc.Id, StringComparison.OrdinalIgnoreCase)) continue;
                string low = dn.ToLowerInvariant();
                if (!low.Contains(keyword)) continue;
                if (loader == "forge" && low.Contains("neoforge")) continue;
                string jf = Path.Combine(d, dn + ".json");
                if (!File.Exists(jf)) continue;
                DateTime wt = File.GetLastWriteTimeUtc(jf);
                if (before.Contains(dn) && wt < started) continue;

                bool forThisMc = low.Contains(mc.Id.ToLowerInvariant());
                if (!forThisMc)
                {
                    try { forThisMc = Str(Parse(File.ReadAllText(jf, Encoding.UTF8)), "inheritsFrom") == mc.Id; }
                    catch { }
                }
                if (!forThisMc) continue;
                if (wt > bestTime) { bestTime = wt; bestJson = jf; }
            }
            if (bestJson == null)
                throw new InvalidOperationException(label + " was installed, but its version file wasn't found.");

            report(label + " installed.", 0.5);
            return Parse(File.ReadAllText(bestJson, Encoding.UTF8));
        }

        static async Task<Dictionary<string, object>> InstallOptiFineAsync(McVersionInfo mc, Dictionary<string, object> vanilla,
            string mcJar, string java, string build, Action<string, double> report, System.Threading.CancellationToken ct)
        {
            string type, patch;
            SplitOptiFine(build, out type, out patch);
            string ofVer = mc.Id + "_" + type + "_" + patch;
            string ofJar = Path.Combine(Root, "installers", "OptiFine_" + ofVer + ".jar");

            report("Downloading OptiFine...", 0.24);
            DlItem di = new DlItem();
            di.Url = "https://bmclapi2.bangbang93.com/optifine/" + Uri.EscapeDataString(mc.Id) + "/" +
                Uri.EscapeDataString(type) + "/" + Uri.EscapeDataString(patch);
            di.Path = ofJar;
            di.Size = 0;
            if (!IsDone(di)) await DownloadOneAsync(di, ct);

            // OptiFine's own patcher turns the game jar into the OptiFine library
            string libDir = Path.Combine(Root, "libraries", "optifine", "OptiFine", ofVer);
            Directory.CreateDirectory(libDir);
            string outJar = Path.Combine(libDir, "OptiFine-" + ofVer + ".jar");
            if (!File.Exists(outJar) || new FileInfo(outJar).Length == 0)
            {
                report("Installing OptiFine...", 0.35);
                StringBuilder log = new StringBuilder();
                int code = await RunProcessAsync(java,
                    "-cp " + A(ofJar) + " optifine.Patcher " + A(mcJar) + " " + A(ofJar) + " " + A(outJar),
                    Root, log, null, ct);
                if (code != 0 || !File.Exists(outJar))
                    throw new InvalidOperationException("OptiFine couldn't be installed (code " + code + ").\n" + Tail(log.ToString(), 10));
            }

            // the "launchwrapper" that is packed inside the OptiFine installer
            string lwVer = null;
            using (System.IO.Compression.ZipArchive z = System.IO.Compression.ZipFile.OpenRead(ofJar))
            {
                System.IO.Compression.ZipArchiveEntry tx = z.GetEntry("launchwrapper-of.txt");
                if (tx != null)
                {
                    using (StreamReader r = new StreamReader(tx.Open()))
                        lwVer = r.ReadToEnd().Trim();
                }
                if (!string.IsNullOrEmpty(lwVer))
                {
                    System.IO.Compression.ZipArchiveEntry lj = z.GetEntry("launchwrapper-of-" + lwVer + ".jar");
                    if (lj != null)
                    {
                        string lwDir = Path.Combine(Root, "libraries", "optifine", "launchwrapper-of", lwVer);
                        Directory.CreateDirectory(lwDir);
                        string lwPath = Path.Combine(lwDir, "launchwrapper-of-" + lwVer + ".jar");
                        if (!File.Exists(lwPath)) System.IO.Compression.ZipFileExtensions.ExtractToFile(lj, lwPath, true);
                    }
                    else lwVer = null;
                }
            }

            string pid = mc.Id + "-OptiFine_" + type + "_" + patch;
            Dictionary<string, object> prof = new Dictionary<string, object>();
            prof["id"] = pid;
            prof["inheritsFrom"] = mc.Id;
            prof["type"] = Str(vanilla, "type") ?? "release";
            prof["mainClass"] = "net.minecraft.launchwrapper.Launch";
            ArrayList libs = new ArrayList();
            libs.Add(NamedLib("optifine:OptiFine:" + ofVer));
            libs.Add(NamedLib(!string.IsNullOrEmpty(lwVer) ? "optifine:launchwrapper-of:" + lwVer : "net.minecraft:launchwrapper:1.12"));
            prof["libraries"] = libs;
            if (Obj(vanilla, "arguments") != null)
            {
                Dictionary<string, object> args = new Dictionary<string, object>();
                ArrayList g = new ArrayList();
                g.Add("--tweakClass");
                g.Add("optifine.OptiFineTweaker");
                args["game"] = g;
                args["jvm"] = new ArrayList();
                prof["arguments"] = args;
            }
            else
            {
                prof["minecraftArguments"] = (Str(vanilla, "minecraftArguments") ?? "") + " --tweakClass optifine.OptiFineTweaker";
            }

            string pdir = Path.Combine(Root, "versions", pid);
            Directory.CreateDirectory(pdir);
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            File.WriteAllText(Path.Combine(pdir, pid + ".json"), ser.Serialize(prof), Encoding.UTF8);

            report("OptiFine installed.", 0.5);
            return prof;
        }

        public static async Task InstallAsync(McVersionInfo mc, string loader, string loaderVersion, string name,
            Action<string, double> report, System.Threading.CancellationToken ct)
        {
            ServicePointManager.DefaultConnectionLimit = 32;

            report("Getting version info...", 0.0);
            string vText = await GetTextAsync(mc.Url, ct);
            Dictionary<string, object> vanilla = Parse(vText);
            string vDir = Path.Combine(Root, "versions", mc.Id);
            Directory.CreateDirectory(vDir);
            File.WriteAllText(Path.Combine(vDir, mc.Id + ".json"), vText, Encoding.UTF8);

            Dictionary<string, object> merged = vanilla;
            if (loader == "fabric")
            {
                report("Getting Fabric loader info...", 0.01);
                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                ArrayList loaders = ser.Deserialize<ArrayList>(
                    await GetTextAsync(FabricMeta + "versions/loader/" + Uri.EscapeDataString(mc.Id), ct));

                string loaderVer = null;
                if (loaders != null)
                {
                    foreach (object o in loaders)
                    {
                        Dictionary<string, object> ld = Obj(o as Dictionary<string, object>, "loader");
                        if (ld == null) continue;
                        if (loaderVer == null) loaderVer = Str(ld, "version");
                        if (Flag(ld, "stable")) { loaderVer = Str(ld, "version"); break; }
                    }
                }
                if (loaderVer == null)
                    throw new InvalidOperationException("Fabric isn't available for Minecraft " + mc.Id + ".");

                string pText = await GetTextAsync(FabricMeta + "versions/loader/" + Uri.EscapeDataString(mc.Id) +
                    "/" + Uri.EscapeDataString(loaderVer) + "/profile/json", ct);
                Dictionary<string, object> profile = Parse(pText);
                string pid = Str(profile, "id");
                string pDir = Path.Combine(Root, "versions", pid);
                Directory.CreateDirectory(pDir);
                File.WriteAllText(Path.Combine(pDir, pid + ".json"), pText, Encoding.UTF8);
                merged = Merge(vanilla, profile);
            }

            if (loader == "forge" || loader == "neoforge" || loader == "optifine")
            {
                Dictionary<string, object> loaderProfile = await InstallLoaderAsync(mc, vanilla, vDir, loader, loaderVersion, report, ct);
                merged = Merge(vanilla, loaderProfile);

                // the steps below carry on from the middle of the progress bar
                Action<string, double> reportBefore = report;
                report = delegate (string t, double f) { reportBefore(t, 0.5 + f * 0.5); };
            }

            string versionId = Str(merged, "id");
            List<DlItem> items = new List<DlItem>();
            List<NativeJar> natives = new List<NativeJar>();
            List<string> classpath = new List<string>();

            // game jar
            Dictionary<string, object> client = Obj(Obj(vanilla, "downloads"), "client");
            if (client == null || Str(client, "url") == null)
                throw new InvalidOperationException("This version has no client download.");
            string jarPath = Path.Combine(vDir, mc.Id + ".jar");
            DlItem jarItem = new DlItem();
            jarItem.Url = Str(client, "url");
            jarItem.Path = jarPath;
            jarItem.Size = Num(client, "size");
            items.Add(jarItem);

            // libraries
            HashSet<string> seen = new HashSet<string>();
            ArrayList libs = Arr(merged, "libraries");
            if (libs != null)
            {
                foreach (object lo in libs)
                {
                    Dictionary<string, object> lib = lo as Dictionary<string, object>;
                    if (lib == null || !RulesAllow(Arr(lib, "rules"))) continue;

                    string lname = Str(lib, "name") ?? "";
                    string[] parts = lname.Split(':');
                    string key = parts.Length >= 3 ? parts[0] + ":" + parts[1] + (parts.Length > 3 ? ":" + parts[3] : "") : lname;
                    if (!seen.Add(key)) continue;

                    Dictionary<string, object> dl = Obj(lib, "downloads");
                    if (dl != null)
                    {
                        Dictionary<string, object> art = Obj(dl, "artifact");
                        if (art != null && Str(art, "path") != null)
                        {
                            string artPath = Path.Combine(Root, "libraries", Str(art, "path").Replace('/', '\\'));
                            if (!string.IsNullOrEmpty(Str(art, "url")))
                            {
                                DlItem it = new DlItem();
                                it.Url = Str(art, "url");
                                it.Path = artPath;
                                it.Size = Num(art, "size");
                                items.Add(it);
                                classpath.Add(artPath);
                            }
                            else if (File.Exists(artPath))
                            {
                                classpath.Add(artPath);   // Forge builds a few libraries itself
                            }
                        }

                        string cls = Str(Obj(lib, "natives"), "windows");
                        if (cls != null)
                        {
                            cls = cls.Replace("${arch}", "64");
                            Dictionary<string, object> c = Obj(Obj(dl, "classifiers"), cls);
                            if (c != null && Str(c, "url") != null && Str(c, "path") != null)
                            {
                                DlItem it = new DlItem();
                                it.Url = Str(c, "url");
                                it.Path = Path.Combine(Root, "libraries", Str(c, "path").Replace('/', '\\'));
                                it.Size = Num(c, "size");
                                items.Add(it);

                                NativeJar nj = new NativeJar();
                                nj.Path = it.Path;
                                ArrayList ex = Arr(Obj(lib, "extract"), "exclude");
                                if (ex != null) foreach (object x in ex) nj.Exclude.Add(Convert.ToString(x));
                                natives.Add(nj);
                            }
                        }
                    }
                    else
                    {
                        // Fabric style: just a name and a maven address
                        string baseUrl = Str(lib, "url") ?? "https://libraries.minecraft.net/";
                        if (!baseUrl.EndsWith("/")) baseUrl += "/";
                        string rel = MavenPath(lname);
                        if (rel == null) continue;
                        DlItem it = new DlItem();
                        it.Url = baseUrl + rel;
                        it.Path = Path.Combine(Root, "libraries", rel.Replace('/', '\\'));
                        it.Size = 0;
                        items.Add(it);
                        classpath.Add(it.Path);
                    }
                }
            }
            classpath.Add(jarPath);

            // assets
            Dictionary<string, object> ai = Obj(vanilla, "assetIndex");
            if (ai == null || Str(ai, "url") == null) throw new InvalidOperationException("This version has no asset list.");
            string assetsId = Str(ai, "id") ?? Str(vanilla, "assets") ?? "legacy";
            string indexPath = Path.Combine(Root, "assets", "indexes", assetsId + ".json");
            report("Getting the asset list...", 0.02);
            DlItem indexItem = new DlItem();
            indexItem.Url = Str(ai, "url");
            indexItem.Path = indexPath;
            indexItem.Size = Num(ai, "size");
            if (!IsDone(indexItem)) await DownloadOneAsync(indexItem, ct);

            Dictionary<string, object> index = Parse(File.ReadAllText(indexPath, Encoding.UTF8));
            Dictionary<string, object> objects = Obj(index, "objects");
            if (objects != null)
            {
                foreach (KeyValuePair<string, object> kv in objects)
                {
                    Dictionary<string, object> ao = kv.Value as Dictionary<string, object>;
                    string hash = Str(ao, "hash");
                    if (hash == null || hash.Length < 2) continue;
                    string h2 = hash.Substring(0, 2);
                    DlItem it = new DlItem();
                    it.Url = AssetsUrl + h2 + "/" + hash;
                    it.Path = Path.Combine(Root, "assets", "objects", h2, hash);
                    it.Size = Num(ao, "size");
                    items.Add(it);
                }
            }

            // log4j config (security fix for old versions)
            string logArg = null;
            Dictionary<string, object> lc = Obj(Obj(vanilla, "logging"), "client");
            Dictionary<string, object> lf = Obj(lc, "file");
            if (lf != null && Str(lf, "url") != null && Str(lf, "id") != null)
            {
                DlItem it = new DlItem();
                it.Url = Str(lf, "url");
                it.Path = Path.Combine(Root, "assets", "log_configs", Str(lf, "id"));
                it.Size = Num(lf, "size");
                items.Add(it);
                logArg = (Str(lc, "argument") ?? "").Replace("${path}", it.Path);
            }

            // Java (Mojang's own runtime, like the official launcher)
            report("Getting Java...", 0.03);
            string component = Str(Obj(vanilla, "javaVersion"), "component") ?? "jre-legacy";
            string javaw = null;
            try { javaw = await AddRuntimeItemsAsync(component, items, ct); }
            catch (OperationCanceledException) { throw; }
            catch { javaw = null; }

            // download everything that is missing
            report("Downloading files...", 0.05);
            await DownloadAllAsync(items, report, ct);

            if (javaw == null || !File.Exists(javaw)) javaw = FindSystemJava();
            if (javaw == null)
                throw new InvalidOperationException("Couldn't get Java. Install Java and try again.");

            report("Finishing...", 0.97);
            string nativesDir = Path.Combine(Root, "natives", versionId);
            ExtractNatives(natives, nativesDir);

            string instDir = Path.Combine(Root, "instances", name);
            Directory.CreateDirectory(instDir);

            string assetsRoot = Path.Combine(Root, "assets");
            string gameAssets = assetsRoot;
            bool isVirtual = Flag(index, "virtual");
            bool toResources = Flag(index, "map_to_resources");
            if (isVirtual) gameAssets = Path.Combine(assetsRoot, "virtual", assetsId);
            if ((isVirtual || toResources) && objects != null)
            {
                foreach (KeyValuePair<string, object> kv in objects)
                {
                    string hash = Str(kv.Value as Dictionary<string, object>, "hash");
                    if (hash == null || hash.Length < 2) continue;
                    string src = Path.Combine(assetsRoot, "objects", hash.Substring(0, 2), hash);
                    string rel = kv.Key.Replace('/', '\\');
                    if (isVirtual) CopyIfMissing(src, Path.Combine(gameAssets, rel));
                    if (toResources) CopyIfMissing(src, Path.Combine(instDir, "resources", rel));
                }
            }

            // ---------- build the launch command ----------
            string offlineUuid = OfflineAccount.GetOfflineUuid("Player");
            Dictionary<string, string> vars = new Dictionary<string, string>();
            vars["auth_player_name"] = "Player";
            vars["version_name"] = versionId;
            vars["game_directory"] = instDir;
            vars["assets_root"] = assetsRoot;
            vars["assets_index_name"] = assetsId;
            vars["game_assets"] = gameAssets;
            vars["auth_uuid"] = offlineUuid;
            vars["auth_access_token"] = "0";
            vars["auth_session"] = "0";
            vars["clientid"] = "0";
            vars["auth_xuid"] = "0";
            vars["user_type"] = "legacy";
            vars["version_type"] = Str(merged, "type") ?? "release";
            vars["user_properties"] = "{}";
            vars["natives_directory"] = nativesDir;
            vars["launcher_name"] = "FinnyLauncher";
            vars["launcher_version"] = "1.0";
            vars["library_directory"] = Path.Combine(Root, "libraries");
            vars["classpath_separator"] = ";";
            vars["classpath"] = "%CLASSPATH%";

            List<string> jvm;
            Dictionary<string, object> margs = Obj(merged, "arguments");
            if (margs != null && Arr(margs, "jvm") != null)
            {
                jvm = Expand(Arr(margs, "jvm"), vars);
            }
            else
            {
                jvm = new List<string>();
                jvm.Add("-Djava.library.path=" + nativesDir);
                jvm.Add("-Dminecraft.launcher.brand=FinnyLauncher");
                jvm.Add("-Dminecraft.launcher.version=1.0");
            }

            List<string> game;
            if (margs != null && Arr(margs, "game") != null)
            {
                game = Expand(Arr(margs, "game"), vars);
            }
            else
            {
                game = new List<string>();
                string oldArgs = Str(merged, "minecraftArguments") ?? "";
                foreach (string t in oldArgs.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    game.Add(Subst(t, vars));
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("cd /d " + "\"" + instDir + "\"");

            // The classpath goes into the CLASSPATH variable (several short lines):
            // one .bat line may not be longer than 8191 characters.
            StringBuilder cur = new StringBuilder();
            bool firstLine = true;
            foreach (string cp in classpath)
            {
                if (cur.Length > 0 && cur.Length + cp.Length > 6000)
                {
                    sb.AppendLine("set \"CLASSPATH=" + (firstLine ? "" : "%CLASSPATH%;") + cur.ToString() + "\"");
                    firstLine = false;
                    cur.Length = 0;
                }
                if (cur.Length > 0) cur.Append(';');
                cur.Append(cp);
            }
            if (cur.Length > 0)
                sb.AppendLine("set \"CLASSPATH=" + (firstLine ? "" : "%CLASSPATH%;") + cur.ToString() + "\"");

            StringBuilder line = new StringBuilder();
            line.Append(Q(javaw));
            line.Append(' ').Append(DefaultMemory);
            for (int i = 0; i < jvm.Count; i++)
            {
                if (jvm[i] == "-cp" || jvm[i] == "-classpath") { i++; continue; }   // CLASSPATH is used instead
                line.Append(' ').Append(Q(jvm[i]));
            }
            if (!string.IsNullOrEmpty(logArg)) line.Append(' ').Append(Q(logArg));
            line.Append(' ').Append(Q(Str(merged, "mainClass") ?? "net.minecraft.client.main.Main"));
            foreach (string g in game) line.Append(' ').Append(Q(g));
            sb.Append(line.ToString());

            Store.Write(name, sb.ToString());
            report("Done.", 1.0);
        }
    }

    static class Store
    {
        public static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string Dir = Path.Combine(BaseDir, "versions");

        public static string DotMinecraftDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft"); }
        }

        public static string GetTargetFolderForProjectType(string projectType)
        {
            return LauncherSettings.GetDirectory(projectType);
        }

        public static string PathOf(string name)
        {
            return Path.Combine(Dir, name + ".bat");
        }

        public static bool Exists(string name)
        {
            return File.Exists(PathOf(name));
        }

        public static List<string> Names()
        {
            Directory.CreateDirectory(Dir);
            List<string> list = Directory.GetFiles(Dir, "*.bat")
                .Select(f => Path.GetFileNameWithoutExtension(f)).ToList();
            list.Sort(Natural);
            return list;
        }

        public static string ReadCommand(string name)
        {
            string[] lines = File.ReadAllLines(PathOf(name), Encoding.Default);
            int skip = 0;
            if (lines.Length > 0 && lines[0].Trim().Equals("@echo off", StringComparison.OrdinalIgnoreCase))
                skip = 1;
            return string.Join(Environment.NewLine, lines.Skip(skip).ToArray());
        }

        public static void Write(string name, string command)
        {
            Directory.CreateDirectory(Dir);
            string text = "@echo off" + Environment.NewLine + command + Environment.NewLine;
            File.WriteAllText(PathOf(name), text, Encoding.Default);
        }

        public static int Natural(string a, string b)
        {
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
                {
                    int si = i, sj = j;
                    while (i < a.Length && char.IsDigit(a[i])) i++;
                    while (j < b.Length && char.IsDigit(b[j])) j++;
                    string x = a.Substring(si, i - si).TrimStart('0');
                    string y = b.Substring(sj, j - sj).TrimStart('0');
                    if (x.Length != y.Length) return x.Length - y.Length;
                    int c = string.CompareOrdinal(x, y);
                    if (c != 0) return c;
                }
                else
                {
                    int c = char.ToLowerInvariant(a[i]).CompareTo(char.ToLowerInvariant(b[j]));
                    if (c != 0) return c;
                    i++; j++;
                }
            }
            return (a.Length - i) - (b.Length - j);
        }
    }

    static class VersionPaths
    {
        public static string SubFolderFor(string projectType)
        {
            string pt = (projectType ?? "mod").ToLowerInvariant();
            if (pt == "resourcepack") return "resourcepacks";
            if (pt == "shader") return "shaderpacks";
            if (pt == "modpack") return "modpacks";
            return "mods";
        }

        static string Clean(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim().Trim('"').Replace("%%", "%");
            try { s = Environment.ExpandEnvironmentVariables(s); } catch { }
            s = s.Replace('/', '\\');
            try
            {
                if (!Path.IsPathRooted(s)) s = Path.Combine(Store.BaseDir, s);
                s = Path.GetFullPath(s);
            }
            catch { return null; }
            return s.TrimEnd('\\');
        }

        // Returns the path cut at the ".minecraft" folder, or null if there is none.
        static string CutAtDotMinecraft(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string p = path.Replace('/', '\\');
            int from = 0;
            while (true)
            {
                int idx = p.IndexOf("\\.minecraft", from, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return null;
                int end = idx + "\\.minecraft".Length;
                if (end == p.Length || p[end] == '\\') return p.Substring(0, end);
                from = end;
            }
        }

        public static string GetGameDir(string command)
        {
            string gameDir = null;
            if (!string.IsNullOrWhiteSpace(command))
            {
                // 1) --gameDir is used exactly as written, e.g.
                //    F:\Minecraft\.minecraft\versions\Finny  ->  ...\versions\Finny\mods
                Match m = Regex.Match(command, @"--?gameDir\s+(?:""([^""]*)""|(\S+))", RegexOptions.IgnoreCase);
                if (m.Success)
                    gameDir = Clean(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                if (gameDir != null) return gameDir;

                // 2) no gameDir: find the version's jar, e.g. ...\versions\Name\Name.jar -> ...\versions\Name
                Match jar = Regex.Match(command,
                    @"([A-Za-z]:[\\/][^""\r\n]*?[\\/]versions[\\/][^\\/""\r\n]+)[\\/][^\\/""\r\n]+\.jar",
                    RegexOptions.IgnoreCase);
                if (jar.Success)
                {
                    string jd = Clean(jar.Groups[1].Value);
                    if (jd != null) return jd;
                }

                // 3) last resort: the .minecraft folder found anywhere in the command
                foreach (Match pm in Regex.Matches(command,
                    @"[A-Za-z]:[\\/][^""\r\n]*?[\\/]\.minecraft(?=[\\/""\s]|$)", RegexOptions.IgnoreCase))
                {
                    string cand = Clean(pm.Value);
                    if (cand != null) return cand;
                }
            }
            return Store.DotMinecraftDir;
        }

        // The game folder (the folder that holds mods, saves, config...) of a launcher version.
        public static string GetGameDirOf(string versionName)
        {
            string cmd = "";
            try { if (!string.IsNullOrEmpty(versionName)) cmd = Store.ReadCommand(versionName); } catch { }
            return GetGameDir(cmd);
        }

        // Folder for a given launcher version + content type. Creates it if missing.
        public static string GetTargetFolder(string versionName, string projectType)
        {
            string cmd = "";
            try { if (!string.IsNullOrEmpty(versionName)) cmd = Store.ReadCommand(versionName); } catch { }
            string dir = Path.Combine(GetGameDir(cmd), SubFolderFor(projectType));
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    static class VersionDetector
    {
        static readonly Regex NumRegex = new Regex(@"(?<![\d.])\d+\.\d+(?:\.\d+)?(?![\d.])", RegexOptions.Compiled);

        static string ArgValue(string cmd, string arg)
        {
            Match m = Regex.Match(cmd, Regex.Escape(arg) + @"\s+(?:""([^""]*)""|(\S+))", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        }

        static void AddNumbers(string text, List<string> into)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (Match m in NumRegex.Matches(text))
                if (!into.Contains(m.Value)) into.Add(m.Value);
        }

        static string LoaderFrom(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string t = text.ToLowerInvariant();
            if (t.Contains("neoforge")) return "neoforge";
            if (t.Contains("quilt")) return "quilt";
            if (t.Contains("fabric")) return "fabric";
            if (t.Contains("forge")) return "forge";
            return null;
        }

        public static void Detect(string versionName, out List<string> mcCandidates, out string loader)
        {
            mcCandidates = new List<string>();
            loader = null;

            string cmd = "";
            try { cmd = Store.ReadCommand(versionName) ?? ""; } catch { }

            if (cmd.Length > 0)
            {
                string fmlMc = ArgValue(cmd, "--fml.mcVersion");
                string ver = ArgValue(cmd, "--version");
                string launchTarget = ArgValue(cmd, "--launchTarget");

                // ---- Minecraft version candidates (best sources first) ----
                AddNumbers(fmlMc, mcCandidates);
                AddNumbers(ver, mcCandidates);
                Match vf = Regex.Match(cmd, @"[\\/]versions[\\/]([^\\/""\s]+)", RegexOptions.IgnoreCase);
                if (vf.Success) AddNumbers(vf.Groups[1].Value, mcCandidates);

                // ---- loader ----
                loader = LoaderFrom((ver ?? "") + " " + (launchTarget ?? ""));
                if (loader == null) loader = LoaderFrom(cmd);
            }

            // ---- fallback: the version's name, e.g. "Fabric 26.3" ----
            AddNumbers(versionName, mcCandidates);
            if (loader == null) loader = LoaderFrom(versionName);
        }

        // Picks the most likely Minecraft version out of the candidates.
        public static string PickBest(List<string> candidates, List<string> known)
        {
            foreach (string c in candidates)
                foreach (string k in known)
                    if (string.Equals(c, k, StringComparison.OrdinalIgnoreCase)) return k;

            foreach (string c in candidates)
                if (c.StartsWith("1.")) return c;
            foreach (string c in candidates)
            {
                int major;
                if (int.TryParse(c.Split('.')[0], out major) && major >= 26) return c;
            }
            return candidates.Count > 0 ? candidates[0] : null;
        }
    }

    class ModSearchPage
    {
        public List<ModSearchItem> Items = new List<ModSearchItem>();
        public int Total;
    }

    class ModSearchItem
    {
        public string ProjectId { get; set; }
        public string Slug { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public string IconUrl { get; set; }
        public string Author { get; set; }
        public string ProjectType { get; set; }
    }

    class ModDepInfo
    {
        public string ProjectId { get; set; }
        public string DependencyType { get; set; }
        public string ResolvedName { get; set; }
        public string DownloadUrl { get; set; }
        public string FileName { get; set; }
    }

    class ModVersionMatch
    {
        public string VersionId { get; set; }
        public string Name { get; set; }
        public string VersionNumber { get; set; }
        public string DownloadUrl { get; set; }
        public string FileName { get; set; }
        public List<ModDepInfo> Dependencies { get; set; }
    }

    static class ModrinthApi
    {
        static readonly Regex ReleaseVersionRegex = new Regex(@"^\d+\.\d+(\.\d+)?$", RegexOptions.Compiled);

        static WebClient MakeClient()
        {
            WebClient wc = new WebClient();
            wc.Encoding = Encoding.UTF8;
            wc.Headers.Add("User-Agent", "FinnyLauncher/1.0 (windows-desktop)");
            return wc;
        }

        public static async Task<string> GetJsonAsync(string url)
        {
            using (WebClient wc = MakeClient())
            {
                return await wc.DownloadStringTaskAsync(url);
            }
        }

        public static async Task<byte[]> DownloadBytesAsync(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            try
            {
                using (WebClient wc = MakeClient())
                {
                    return await wc.DownloadDataTaskAsync(url);
                }
            }
            catch
            {
                return null;
            }
        }

        public static async Task DownloadFileAsync(string url, string destPath)
        {
            using (WebClient wc = MakeClient())
            {
                await wc.DownloadFileTaskAsync(new Uri(url), destPath);
            }
        }

        // Finds Modrinth projects by the SHA-1 hash of installed files.
        // Result: hash -> { projectId, title }   (files Modrinth doesn't know are simply missing)
        public static async Task<Dictionary<string, string[]>> LookupHashesAsync(List<string> hashes)
        {
            Dictionary<string, string[]> result = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            if (hashes == null || hashes.Count == 0) return result;

            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;

            Dictionary<string, object> req = new Dictionary<string, object>();
            req["hashes"] = hashes;
            req["algorithm"] = "sha1";

            string json;
            using (WebClient wc = MakeClient())
            {
                wc.Headers[HttpRequestHeader.ContentType] = "application/json";
                json = await wc.UploadStringTaskAsync("https://api.modrinth.com/v2/version_files", "POST", ser.Serialize(req));
            }

            Dictionary<string, object> map = ser.Deserialize<Dictionary<string, object>>(json);
            if (map == null) return result;

            Dictionary<string, string> hashToProject = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            List<string> projectIds = new List<string>();
            foreach (KeyValuePair<string, object> kv in map)
            {
                Dictionary<string, object> ver = kv.Value as Dictionary<string, object>;
                if (ver == null || !ver.ContainsKey("project_id") || ver["project_id"] == null) continue;
                string pid = Convert.ToString(ver["project_id"]);
                hashToProject[kv.Key] = pid;
                if (!projectIds.Contains(pid)) projectIds.Add(pid);
            }

            Dictionary<string, string> titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < projectIds.Count; i += 50)
            {
                List<string> chunk = projectIds.Skip(i).Take(50).ToList();
                string pj = await GetJsonAsync("https://api.modrinth.com/v2/projects?ids=" + Uri.EscapeDataString(ser.Serialize(chunk)));
                ArrayList arr = ser.Deserialize<ArrayList>(pj);
                if (arr == null) continue;
                foreach (object o in arr)
                {
                    Dictionary<string, object> p = o as Dictionary<string, object>;
                    if (p == null || !p.ContainsKey("id") || !p.ContainsKey("title")) continue;
                    titles[Convert.ToString(p["id"])] = Convert.ToString(p["title"]);
                }
            }

            foreach (KeyValuePair<string, string> kv in hashToProject)
            {
                string title;
                titles.TryGetValue(kv.Value, out title);
                result[kv.Key] = new string[] { kv.Value, title ?? "" };
            }
            return result;
        }

        public static async Task<List<ModSearchItem>> SearchProjectsAsync(string projectType, string query)
        {
            ModSearchPage page = await SearchProjectsPageAsync(projectType, query, 0);
            return page.Items;
        }

        // One page (25 results) of Modrinth search starting at "offset", plus the total number of hits.
        public static async Task<ModSearchPage> SearchProjectsPageAsync(string projectType, string query, int offset)
        {
            string pt = string.IsNullOrWhiteSpace(projectType) ? "mod" : projectType.Trim().ToLowerInvariant();
            string q = string.IsNullOrWhiteSpace(query) ? "" : Uri.EscapeDataString(query.Trim());
            string url = "https://api.modrinth.com/v2/search?limit=25&offset=" + Math.Max(0, offset) +
                         "&facets=[[\"project_type:" + pt + "\"]]&query=" + q;
            string json = await GetJsonAsync(url);

            JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            Dictionary<string, object> root = ser.Deserialize<Dictionary<string, object>>(json);
            ArrayList hits = root != null && root.ContainsKey("hits") ? root["hits"] as ArrayList : null;

            ModSearchPage page = new ModSearchPage();
            if (root != null && root.ContainsKey("total_hits") && root["total_hits"] != null)
            {
                try { page.Total = Convert.ToInt32(root["total_hits"]); } catch { }
            }
            if (hits == null) return page;

            foreach (object obj in hits)
            {
                Dictionary<string, object> d = obj as Dictionary<string, object>;
                if (d == null) continue;

                page.Items.Add(new ModSearchItem
                {
                    ProjectId = Str(d, "project_id"),
                    Slug = Str(d, "slug"),
                    Title = Str(d, "title"),
                    Description = Str(d, "description"),
                    IconUrl = Str(d, "icon_url"),
                    Author = Str(d, "author"),
                    ProjectType = pt
                });
            }
            return page;
        }

        public static async Task<List<Dictionary<string, object>>> GetProjectVersionsRawAsync(string projectIdOrSlug)
        {
            string url = "https://api.modrinth.com/v2/project/" + Uri.EscapeDataString(projectIdOrSlug) + "/version";
            string json = await GetJsonAsync(url);
            JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            ArrayList arr = ser.Deserialize<ArrayList>(json);
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            if (arr == null) return list;
            foreach (object item in arr)
            {
                Dictionary<string, object> dict = item as Dictionary<string, object>;
                if (dict != null) list.Add(dict);
            }
            return list;
        }

        public static bool IsReleaseVersion(string version)
        {
            return !string.IsNullOrWhiteSpace(version) && ReleaseVersionRegex.IsMatch(version.Trim());
        }

        public static void ExtractOptions(List<Dictionary<string, object>> rawVersions, out List<string> mcVersions, out List<string> loaders)
        {
            HashSet<string> vSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> lSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Dictionary<string, object> ver in rawVersions)
            {
                ArrayList gv = ver.ContainsKey("game_versions") ? ver["game_versions"] as ArrayList : null;
                ArrayList ld = ver.ContainsKey("loaders") ? ver["loaders"] as ArrayList : null;

                bool hasRelease = false;
                if (gv != null)
                {
                    foreach (object x in gv)
                    {
                        if (x == null) continue;
                        string vStr = x.ToString().Trim();
                        if (IsReleaseVersion(vStr))
                        {
                            vSet.Add(vStr);
                            hasRelease = true;
                        }
                    }
                }

                if (hasRelease && ld != null)
                {
                    foreach (object x in ld)
                        if (x != null) lSet.Add(x.ToString().ToLowerInvariant());
                }
            }

            mcVersions = vSet.ToList();
            mcVersions.Sort((a, b) => Store.Natural(b, a));

            loaders = lSet.OrderBy(x => x).ToList();
            if (loaders.Count == 0)
            {
                loaders.AddRange(new[] { "fabric", "forge", "neoforge", "quilt", "minecraft" });
            }
        }

        public static ModVersionMatch FindMatch(List<Dictionary<string, object>> rawVersions, string mcVersion, string loader)
        {
            foreach (Dictionary<string, object> ver in rawVersions)
            {
                ArrayList gv = ver.ContainsKey("game_versions") ? ver["game_versions"] as ArrayList : null;
                ArrayList ld = ver.ContainsKey("loaders") ? ver["loaders"] as ArrayList : null;

                bool versionOk = gv != null && gv.Cast<object>().Any(x => x != null && string.Equals(x.ToString(), mcVersion, StringComparison.OrdinalIgnoreCase));
                bool loaderOk = (ld == null || ld.Count == 0) ||
                    ld.Cast<object>().Any(x => x != null && string.Equals(x.ToString(), loader, StringComparison.OrdinalIgnoreCase));

                if (!versionOk || !loaderOk) continue;

                ArrayList files = ver.ContainsKey("files") ? ver["files"] as ArrayList : null;
                if (files == null || files.Count == 0) continue;

                Dictionary<string, object> chosenFile = files[0] as Dictionary<string, object>;
                foreach (object fObj in files)
                {
                    Dictionary<string, object> fDict = fObj as Dictionary<string, object>;
                    if (fDict != null && fDict.ContainsKey("primary") && fDict["primary"] is bool && (bool)fDict["primary"])
                    {
                        chosenFile = fDict;
                        break;
                    }
                }

                List<ModDepInfo> deps = new List<ModDepInfo>();
                ArrayList rawDeps = ver.ContainsKey("dependencies") ? ver["dependencies"] as ArrayList : null;
                if (rawDeps != null)
                {
                    foreach (object dObj in rawDeps)
                    {
                        Dictionary<string, object> dd = dObj as Dictionary<string, object>;
                        if (dd == null) continue;
                        string depType = Str(dd, "dependency_type");
                        string depProj = Str(dd, "project_id");
                        deps.Add(new ModDepInfo
                        {
                            ProjectId = depProj,
                            DependencyType = string.IsNullOrEmpty(depType) ? "unknown" : depType,
                            ResolvedName = string.IsNullOrEmpty(depProj) ? "External / Versioned" : depProj
                        });
                    }
                }

                return new ModVersionMatch
                {
                    VersionId = Str(ver, "id"),
                    Name = Str(ver, "name"),
                    VersionNumber = Str(ver, "version_number"),
                    DownloadUrl = chosenFile != null ? Str(chosenFile, "url") : "",
                    FileName = chosenFile != null ? Str(chosenFile, "filename") : "",
                    Dependencies = deps
                };
            }
            return null;
        }

        public static async Task ResolveDependenciesAsync(ModVersionMatch match, string mcVersion, string loader)
        {
            if (match == null || match.Dependencies == null) return;
            foreach (ModDepInfo dep in match.Dependencies)
            {
                if (string.IsNullOrWhiteSpace(dep.ProjectId)) continue;
                try
                {
                    string projJson = await GetJsonAsync("https://api.modrinth.com/v2/project/" + Uri.EscapeDataString(dep.ProjectId));
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    Dictionary<string, object> pDict = ser.Deserialize<Dictionary<string, object>>(projJson);
                    string pTitle = pDict != null ? Str(pDict, "title") : "";
                    if (!string.IsNullOrEmpty(pTitle)) dep.ResolvedName = pTitle;

                    List<Dictionary<string, object>> depVers = await GetProjectVersionsRawAsync(dep.ProjectId);
                    ModVersionMatch depMatch = FindMatch(depVers, mcVersion, loader);
                    if (depMatch != null && !string.IsNullOrEmpty(depMatch.DownloadUrl) && !string.IsNullOrEmpty(depMatch.FileName))
                    {
                        dep.DownloadUrl = depMatch.DownloadUrl;
                        dep.FileName = depMatch.FileName;
                    }
                }
                catch { }
            }
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return "";
            return d[key].ToString();
        }
    }

    class InstalledEntry
    {
        public string FullPath;
        public string DisplayName;
        public bool Enabled;
        public bool IsDir;
        public long Size;
        public string FileName;          // the real file name on disk (ends with .disabled when switched off)
        public string Title;             // the name of the mod / pack - what the list shows
        public bool Checked;             // already looked up on Modrinth (or installed by this launcher)
        public TextBlock TitleBlock;     // the list row's text, so the name can change once Modrinth answered
    }

    static class InstalledScanner
    {
        const string DisabledExt = ".disabled";

        public static List<InstalledEntry> Scan(string dir, string projectType)
        {
            List<InstalledEntry> list = new List<InstalledEntry>();
            if (!Directory.Exists(dir)) return list;
            bool modsOnly = !(projectType == "resourcepack" || projectType == "shader" || projectType == "modpack");

            foreach (string f in Directory.GetFiles(dir))
            {
                try
                {
                    if ((File.GetAttributes(f) & FileAttributes.Hidden) != 0) continue;
                    string name = Path.GetFileName(f);
                    if (name.StartsWith(".")) continue;   // the launcher's own notes
                    bool disabled = name.EndsWith(DisabledExt, StringComparison.OrdinalIgnoreCase);
                    string baseName = disabled ? name.Substring(0, name.Length - DisabledExt.Length) : name;
                    if (modsOnly && !baseName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;

                    InstalledEntry e = new InstalledEntry();
                    e.FullPath = f;
                    e.FileName = name;
                    e.DisplayName = baseName;
                    e.Enabled = !disabled;
                    e.IsDir = false;
                    e.Size = new FileInfo(f).Length;
                    list.Add(e);
                }
                catch { }
            }

            if (!modsOnly)
            {
                foreach (string d in Directory.GetDirectories(dir))
                {
                    try
                    {
                        string name = Path.GetFileName(d);
                        if (name.StartsWith(".")) continue;
                        bool disabled = name.EndsWith(DisabledExt, StringComparison.OrdinalIgnoreCase);
                        InstalledEntry e = new InstalledEntry();
                        e.FullPath = d;
                        e.FileName = name;
                        e.DisplayName = disabled ? name.Substring(0, name.Length - DisabledExt.Length) : name;
                        e.Enabled = !disabled;
                        e.IsDir = true;
                        list.Add(e);
                    }
                    catch { }
                }
            }

            list.Sort((a, b) => Store.Natural(a.DisplayName, b.DisplayName));
            return list;
        }

        // Renames the item to enable/disable it. Returns the new path.
        public static string SetEnabled(InstalledEntry e, bool enable)
        {
            string current = e.FullPath;
            string target;
            if (enable)
            {
                if (!current.EndsWith(DisabledExt, StringComparison.OrdinalIgnoreCase)) return current;
                target = current.Substring(0, current.Length - DisabledExt.Length);
            }
            else
            {
                if (current.EndsWith(DisabledExt, StringComparison.OrdinalIgnoreCase)) return current;
                target = current + DisabledExt;
            }

            if (File.Exists(target) || Directory.Exists(target))
                throw new IOException("An item with the name \"" + Path.GetFileName(target) + "\" already exists.");

            if (e.IsDir) Directory.Move(current, target);
            else File.Move(current, target);
            return target;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            return (bytes / (1024.0 * 1024.0)).ToString("0.#") + " MB";
        }
    }

    // ======================================================================
    //  Real names for installed files: the mod's name instead of
    //  "sodium-fabric-0.5.8+mc1.20.1.jar". Sources, best first:
    //  1) the note the launcher writes when it installs something (.finny-installed.json)
    //  2) Modrinth (found by the file's hash)   3) the mod's own info file   4) a cleaned file name
    //  The same note also remembers WHICH projects are installed, so the "Installed" badge
    //  on the cards survives a restart.
    // ======================================================================
    static class InstalledNames
    {
        const string MetaFile = ".finny-installed.json";
        static readonly object gate = new object();
        static readonly Dictionary<string, MetaBox> boxes = new Dictionary<string, MetaBox>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> jarTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        class MetaBox
        {
            public DateTime Stamp;
            public Dictionary<string, object> Files = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        static string S(Dictionary<string, object> d, string k)
        {
            return d != null && d.ContainsKey(k) && d[k] != null ? Convert.ToString(d[k]) : null;
        }

        static long N(Dictionary<string, object> d, string k)
        {
            string s = S(d, k);
            long n;
            return long.TryParse(s, out n) ? n : -1;
        }

        // reads the note of a folder (kept in memory until the file changes). Call inside lock(gate).
        static MetaBox Open(string dir)
        {
            string p = Path.Combine(dir, MetaFile);
            DateTime stamp = File.Exists(p) ? File.GetLastWriteTimeUtc(p) : DateTime.MinValue;
            MetaBox box;
            if (boxes.TryGetValue(dir, out box) && box.Stamp == stamp) return box;

            box = new MetaBox();
            box.Stamp = stamp;
            if (stamp != DateTime.MinValue)
            {
                try
                {
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    ser.MaxJsonLength = int.MaxValue;
                    Dictionary<string, object> root = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(p, Encoding.UTF8));
                    Dictionary<string, object> files = (root != null && root.ContainsKey("files")) ? root["files"] as Dictionary<string, object> : null;
                    if (files != null)
                    {
                        foreach (KeyValuePair<string, object> kv in files)
                            if (kv.Value is Dictionary<string, object>) box.Files[kv.Key] = kv.Value;
                    }
                }
                catch { }
            }
            boxes[dir] = box;
            return box;
        }

        static void Save(string dir, MetaBox box)
        {
            string p = Path.Combine(dir, MetaFile);
            Dictionary<string, object> root = new Dictionary<string, object>();
            root["files"] = box.Files;
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            Directory.CreateDirectory(dir);
            if (File.Exists(p)) File.SetAttributes(p, FileAttributes.Normal);
            File.WriteAllText(p, ser.Serialize(root), Encoding.UTF8);
            File.SetAttributes(p, FileAttributes.Hidden);
            box.Stamp = File.GetLastWriteTimeUtc(p);
        }

        // remembers "this file is <title> (project <projectId>)" - called right after an install
        public static void Record(string dir, string fileName, string projectId, string title)
        {
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName)) return;
            try
            {
                lock (gate)
                {
                    MetaBox box = Open(dir);
                    Dictionary<string, object> e = new Dictionary<string, object>();
                    if (!string.IsNullOrEmpty(title)) e["title"] = title;
                    e["projectId"] = projectId ?? "";
                    string fp = Path.Combine(dir, fileName);
                    e["size"] = File.Exists(fp) ? new FileInfo(fp).Length : -1L;
                    e["checked"] = true;
                    box.Files[fileName] = e;
                    Save(dir, box);
                }
            }
            catch { }
        }

        // is this Modrinth project installed in that folder (and the file still there)?
        public static bool HasProject(string dir, string projectId)
        {
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(projectId) || !Directory.Exists(dir)) return false;
            try
            {
                lock (gate)
                {
                    MetaBox box = Open(dir);
                    foreach (KeyValuePair<string, object> kv in box.Files)
                    {
                        Dictionary<string, object> e = kv.Value as Dictionary<string, object>;
                        if (!string.Equals(S(e, "projectId"), projectId, StringComparison.OrdinalIgnoreCase)) continue;
                        string fp = Path.Combine(dir, kv.Key);
                        if (File.Exists(fp) || File.Exists(fp + ".disabled") ||
                            Directory.Exists(fp) || Directory.Exists(fp + ".disabled")) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        // quick part (no internet): gives every entry a Title and sorts the list by it
        public static void ResolveLocal(string dir, List<InstalledEntry> list)
        {
            foreach (InstalledEntry e in list)
            {
                string t = null;
                bool seen = false;
                try
                {
                    lock (gate)
                    {
                        MetaBox box = Open(dir);
                        object o;
                        if (box.Files.TryGetValue(e.DisplayName, out o))
                        {
                            Dictionary<string, object> d = o as Dictionary<string, object>;
                            long size = N(d, "size");
                            if (e.IsDir || size < 0 || size == e.Size)
                            {
                                seen = true;
                                t = S(d, "title");
                            }
                        }
                    }
                }
                catch { }
                e.Checked = seen;
                if (t == null && !e.IsDir) t = JarTitle(e);
                if (t == null) t = CleanFileName(e.DisplayName);
                e.Title = t;
            }
            list.Sort((a, b) => Store.Natural(a.Title ?? "", b.Title ?? ""));
        }

        // asks Modrinth (by file hash) for the real name + project of files we haven't looked up yet.
        // Returns true when a title changed. Throws when there is no internet (nothing is saved then).
        public static async Task<bool> ResolveOnlineAsync(string dir, List<InstalledEntry> list)
        {
            List<InstalledEntry> todo = list.Where(x => !x.Checked && !x.IsDir && x.Size > 0 && x.Size < 200L * 1024 * 1024).ToList();
            if (todo.Count == 0) return false;

            Dictionary<string, InstalledEntry> byHash = new Dictionary<string, InstalledEntry>(StringComparer.OrdinalIgnoreCase);
            await Task.Run(delegate
            {
                foreach (InstalledEntry e in todo)
                {
                    try { byHash[Sha1Of(e.FullPath)] = e; }
                    catch { }
                }
            });
            if (byHash.Count == 0) return false;

            Dictionary<string, string[]> found = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            List<string> all = byHash.Keys.ToList();
            for (int i = 0; i < all.Count; i += 100)
            {
                List<string> chunk = all.Skip(i).Take(100).ToList();
                Dictionary<string, string[]> part = await ModrinthApi.LookupHashesAsync(chunk);
                foreach (KeyValuePair<string, string[]> kv in part) found[kv.Key] = kv.Value;
            }

            bool changed = false;
            lock (gate)
            {
                MetaBox box = Open(dir);
                foreach (KeyValuePair<string, InstalledEntry> kv in byHash)
                {
                    InstalledEntry e = kv.Value;
                    string[] hit;
                    found.TryGetValue(kv.Key, out hit);

                    Dictionary<string, object> d = new Dictionary<string, object>();
                    string online = (hit != null && !string.IsNullOrEmpty(hit[1])) ? hit[1] : null;
                    d["title"] = online ?? e.Title;
                    d["projectId"] = hit != null ? hit[0] : "";
                    d["size"] = e.Size;
                    d["checked"] = true;
                    box.Files[e.DisplayName] = d;
                    e.Checked = true;

                    if (online != null && online != e.Title)
                    {
                        e.Title = online;
                        changed = true;
                    }
                }
                try { Save(dir, box); }
                catch { }
            }
            return changed;
        }

        static string Sha1Of(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (SHA1 sha = SHA1.Create())
            {
                byte[] h = sha.ComputeHash(fs);
                StringBuilder sb = new StringBuilder();
                foreach (byte b in h) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        // ---------- the mod's own info file ----------
        static string JarTitle(InstalledEntry e)
        {
            if (!e.DisplayName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) return null;
            string key = e.FullPath + "|" + e.Size;
            lock (gate)
            {
                string c;
                if (jarTitles.TryGetValue(key, out c)) return c;
            }
            string t = ReadJarTitle(e.FullPath);
            lock (gate) { jarTitles[key] = t; }
            return t;
        }

        static string EntryText(System.IO.Compression.ZipArchive z, string name)
        {
            System.IO.Compression.ZipArchiveEntry en = z.GetEntry(name);
            if (en == null || en.Length > 2 * 1024 * 1024) return null;
            using (StreamReader r = new StreamReader(en.Open(), Encoding.UTF8))
                return r.ReadToEnd();
        }

        static Dictionary<string, object> TryJson(JavaScriptSerializer ser, string text)
        {
            try { return ser.Deserialize<Dictionary<string, object>>(text); }
            catch { return null; }
        }

        static string Good(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            if (s.Contains("${") || s.Contains("@VERSION@")) return null;
            return s;
        }

        static string ReadJarTitle(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (System.IO.Compression.ZipArchive z = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read))
                {
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    ser.MaxJsonLength = int.MaxValue;
                    string t;

                    // Fabric
                    string fabric = EntryText(z, "fabric.mod.json");
                    if (fabric != null)
                    {
                        t = Good(S(TryJson(ser, fabric), "name"));
                        if (t != null) return t;
                    }

                    // Quilt
                    string quilt = EntryText(z, "quilt.mod.json");
                    if (quilt != null)
                    {
                        Dictionary<string, object> qd = TryJson(ser, quilt);
                        Dictionary<string, object> ql = (qd != null && qd.ContainsKey("quilt_loader")) ? qd["quilt_loader"] as Dictionary<string, object> : null;
                        Dictionary<string, object> qm = (ql != null && ql.ContainsKey("metadata")) ? ql["metadata"] as Dictionary<string, object> : null;
                        t = Good(S(qm, "name"));
                        if (t != null) return t;
                    }

                    // Forge / NeoForge
                    foreach (string toml in new string[] { "META-INF/neoforge.mods.toml", "META-INF/mods.toml" })
                    {
                        string tx = EntryText(z, toml);
                        if (tx == null) continue;
                        Match m = Regex.Match(tx, "^\\s*displayName\\s*=\\s*[\"']([^\"'\\r\\n]+)[\"']", RegexOptions.Multiline);
                        if (m.Success)
                        {
                            t = Good(m.Groups[1].Value);
                            if (t != null) return t;
                        }
                    }

                    // old Forge
                    string info = EntryText(z, "mcmod.info");
                    if (info != null)
                    {
                        object o = null;
                        try { o = ser.DeserializeObject(info); }
                        catch { }
                        Dictionary<string, object> od = o as Dictionary<string, object>;
                        System.Collections.IEnumerable seq;
                        if (od != null) seq = od.ContainsKey("modList") ? od["modList"] as System.Collections.IEnumerable : new object[] { od };
                        else seq = o as System.Collections.IEnumerable;
                        if (seq != null)
                        {
                            foreach (object it in seq)
                            {
                                t = Good(S(it as Dictionary<string, object>, "name"));
                                if (t != null) return t;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        // "sodium-fabric-0.5.8+mc1.20.1.jar" -> "Sodium Fabric"
        public static string CleanFileName(string baseName)
        {
            string n = baseName ?? "";
            n = Regex.Replace(n, @"\.(jar|zip|mrpack)$", "", RegexOptions.IgnoreCase);
            Match m = Regex.Match(n, @"[-_+ ]v?\d");
            if (m.Success && m.Index > 0) n = n.Substring(0, m.Index);
            n = Regex.Replace(n, @"\[[^\]]*\]|\([^\)]*\)", "");
            n = n.Replace('_', ' ').Replace('-', ' ').Trim();
            if (n.Length == 0) return baseName;
            if (n == n.ToLowerInvariant())
                n = System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(n);
            return n;
        }
    }

    static class MrPack
    {
        static string Str(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return null;
            return Convert.ToString(d[key]);
        }

        // Combines root + relative path and refuses anything that would leave the root folder.
        static string SafePath(string root, string rel)
        {
            if (string.IsNullOrWhiteSpace(rel)) return null;
            try
            {
                string full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', '\\')));
                return full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ? full : null;
            }
            catch { return null; }
        }

        public static async Task InstallAsync(string packPath, string gameDir, Action<string, double> report)
        {
            ServicePointManager.DefaultConnectionLimit = 32;
            string root = Path.GetFullPath(gameDir).TrimEnd('\\');
            Directory.CreateDirectory(root);

            report("Reading the modpack...", 0.0);
            string indexJson;
            using (System.IO.Compression.ZipArchive z = System.IO.Compression.ZipFile.OpenRead(packPath))
            {
                System.IO.Compression.ZipArchiveEntry ie = z.GetEntry("modrinth.index.json");
                if (ie == null)
                    throw new InvalidDataException("This file isn't a Modrinth modpack (modrinth.index.json is missing).");
                using (StreamReader sr = new StreamReader(ie.Open(), Encoding.UTF8))
                    indexJson = sr.ReadToEnd();
            }

            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            Dictionary<string, object> index = ser.Deserialize<Dictionary<string, object>>(indexJson);
            ArrayList files = (index != null && index.ContainsKey("files")) ? index["files"] as ArrayList : null;

            List<string[]> todo = new List<string[]>();   // { url, destination }
            if (files != null)
            {
                foreach (object o in files)
                {
                    Dictionary<string, object> f = o as Dictionary<string, object>;
                    if (f == null) continue;
                    Dictionary<string, object> env = f.ContainsKey("env") ? f["env"] as Dictionary<string, object> : null;
                    if (Str(env, "client") == "unsupported") continue;   // server-only file
                    ArrayList dls = f.ContainsKey("downloads") ? f["downloads"] as ArrayList : null;
                    if (dls == null || dls.Count == 0) continue;
                    string dest = SafePath(root, Str(f, "path"));
                    if (dest == null) continue;
                    todo.Add(new string[] { Convert.ToString(dls[0]), dest });
                }
            }

            int done = 0;
            int total = Math.Max(1, todo.Count);
            using (System.Threading.SemaphoreSlim gate = new System.Threading.SemaphoreSlim(6))
            {
                List<Task> tasks = new List<Task>();
                foreach (string[] t in todo)
                {
                    string[] job = t;
                    tasks.Add(Task.Run(async delegate
                    {
                        await gate.WaitAsync();
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(job[1]));
                            await ModrinthApi.DownloadFileAsync(job[0], job[1]);
                            int c = System.Threading.Interlocked.Increment(ref done);
                            report("Downloading modpack files... " + c + " / " + todo.Count, 0.9 * c / total);
                        }
                        finally { gate.Release(); }
                    }));
                }
                await Task.WhenAll(tasks);
            }

            report("Copying the pack's settings and resources...", 0.92);
            await Task.Run(delegate { ApplyOverrides(packPath, root); });
            report("Done.", 1.0);
        }

        static void ApplyOverrides(string packPath, string root)
        {
            string[] prefixes = new string[] { "overrides/", "client-overrides/" };
            using (System.IO.Compression.ZipArchive z = System.IO.Compression.ZipFile.OpenRead(packPath))
            {
                foreach (string prefix in prefixes)
                {
                    foreach (System.IO.Compression.ZipArchiveEntry e in z.Entries)
                    {
                        string n = e.FullName.Replace('\\', '/');
                        if (!n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.IsNullOrEmpty(e.Name)) continue;   // folder entry
                        string dest = SafePath(root, n.Substring(prefix.Length));
                        if (dest == null) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        System.IO.Compression.ZipFileExtensions.ExtractToFile(e, dest, true);
                    }
                }
            }
        }
    }

    static class AccessConfig
    {
        static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FinnyLauncher");
        static readonly string FilePath = Path.Combine(Dir, "access.json");
        const int Iterations = 20000;

        public static bool Configured;     // the first-run question has been answered
        public static bool NormalUser;     // no admin mode, no password: everything is unlocked
        public static bool StartInAdmin;   // true right after the administrator set the password
        static byte[] salt;
        static byte[] hash;

        public static void Load()
        {
            Configured = false;
            NormalUser = false;
            try
            {
                if (!File.Exists(FilePath)) return;
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(
                    File.ReadAllText(FilePath, Encoding.UTF8));
                if (d == null || !d.ContainsKey("mode")) return;
                string mode = Convert.ToString(d["mode"]);
                if (mode == "normal")
                {
                    NormalUser = true;
                    Configured = true;
                    return;
                }
                if (mode == "admin" && d.ContainsKey("salt") && d.ContainsKey("hash"))
                {
                    salt = Convert.FromBase64String(Convert.ToString(d["salt"]));
                    hash = Convert.FromBase64String(Convert.ToString(d["hash"]));
                    Configured = salt.Length > 0 && hash.Length > 0;
                }
            }
            catch { Configured = false; NormalUser = false; }
        }

        static byte[] Derive(string password, byte[] s)
        {
            using (System.Security.Cryptography.Rfc2898DeriveBytes k =
                new System.Security.Cryptography.Rfc2898DeriveBytes(password ?? "", s, Iterations))
                return k.GetBytes(32);
        }

        public static bool Verify(string password)
        {
            if (NormalUser || salt == null || hash == null) return false;
            byte[] h = Derive(password, salt);
            if (h.Length != hash.Length) return false;
            int diff = 0;
            for (int i = 0; i < h.Length; i++) diff |= h[i] ^ hash[i];
            return diff == 0;
        }

        static bool Write(string mode, byte[] s, byte[] h)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["mode"] = mode;
                if (s != null) d["salt"] = Convert.ToBase64String(s);
                if (h != null) d["hash"] = Convert.ToBase64String(h);
                JavaScriptSerializer ser = new JavaScriptSerializer();
                File.WriteAllText(FilePath, ser.Serialize(d), Encoding.UTF8);
                return true;
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show("Couldn't save the access settings:\n" + ex.Message,
                    "Minecraft Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        // Saves a new administrator password (used for first-time setup and for changing it).
        public static bool SetAdmin(string password)
        {
            byte[] s = new byte[16];
            using (System.Security.Cryptography.RNGCryptoServiceProvider rng =
                new System.Security.Cryptography.RNGCryptoServiceProvider())
                rng.GetBytes(s);
            byte[] h = Derive(password, s);
            if (!Write("admin", s, h)) return false;
            salt = s;
            hash = h;
            Configured = true;
            NormalUser = false;
            return true;
        }

        public static bool SetNormalUser()
        {
            if (!Write("normal", null, null)) return false;
            salt = null;
            hash = null;
            Configured = true;
            NormalUser = true;
            return true;
        }
    }

    static class LauncherSettings
    {
        static readonly string SettingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FinnyLauncher");
        static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

        public static string OfflineUsername = "Player";
        public static string ModsDirectory = Fallback("mods");
        public static string ShadersDirectory = Fallback("shaderpacks");
        public static string ModpacksDirectory = Fallback("modpacks");
        public static string ResourcePacksDirectory = Fallback("resourcepacks");

        static string Fallback(string sub)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft", sub);
        }

        public static string GetDirectory(string projectType)
        {
            string pt = (projectType ?? "mod").ToLowerInvariant();
            string dir;
            string sub;
            if (pt == "resourcepack") { dir = ResourcePacksDirectory; sub = "resourcepacks"; }
            else if (pt == "shader") { dir = ShadersDirectory; sub = "shaderpacks"; }
            else if (pt == "modpack") { dir = ModpacksDirectory; sub = "modpacks"; }
            else { dir = ModsDirectory; sub = "mods"; }
            return string.IsNullOrWhiteSpace(dir) ? Fallback(sub) : dir;
        }

        static string ReadPath(Dictionary<string, object> data, string key, string current)
        {
            if (!data.ContainsKey(key) || data[key] == null) return current;
            string path = Convert.ToString(data[key]);
            if (string.IsNullOrWhiteSpace(path)) return current;
            try { return Path.GetFullPath(path); } catch { return current; }
        }

        public static void Load()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return;
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                Dictionary<string, object> data = serializer.Deserialize<Dictionary<string, object>>(
                    File.ReadAllText(SettingsPath, Encoding.UTF8));
                if (data == null) return;
                if (data.ContainsKey("offlineUsername") && data["offlineUsername"] != null)
                {
                    string u = Convert.ToString(data["offlineUsername"]).Trim();
                    if (!string.IsNullOrEmpty(u)) OfflineUsername = u;
                }
                ModsDirectory = ReadPath(data, "modsDirectory", ModsDirectory);
                ShadersDirectory = ReadPath(data, "shadersDirectory", ShadersDirectory);
                ModpacksDirectory = ReadPath(data, "modpacksDirectory", ModpacksDirectory);
                ResourcePacksDirectory = ReadPath(data, "resourcePacksDirectory", ResourcePacksDirectory);
            }
            catch { }
        }

        public static void SaveUsername(string username)
        {
            string clean = string.IsNullOrWhiteSpace(username) ? "Player" : username.Trim();
            OfflineUsername = clean;
            Save(ModsDirectory, ShadersDirectory, ModpacksDirectory, ResourcePacksDirectory);
        }

        public static bool Save(string mods, string shaders, string modpacks, string resourcePacks)
        {
            try
            {
                string m = Path.GetFullPath(mods);
                string s = Path.GetFullPath(shaders);
                string mp = Path.GetFullPath(modpacks);
                string rp = Path.GetFullPath(resourcePacks);

                Directory.CreateDirectory(SettingsDir);
                Dictionary<string, object> data = new Dictionary<string, object>();
                data["offlineUsername"] = OfflineUsername;
                data["modsDirectory"] = m;
                data["shadersDirectory"] = s;
                data["modpacksDirectory"] = mp;
                data["resourcePacksDirectory"] = rp;
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                File.WriteAllText(SettingsPath, serializer.Serialize(data), Encoding.UTF8);

                ModsDirectory = m;
                ShadersDirectory = s;
                ModpacksDirectory = mp;
                ResourcePacksDirectory = rp;
                return true;
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show("Couldn't save launcher settings:\n" + ex.Message,
                    "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }
    }

    // ======================================================================
    //  APP ICON (drawn in code, saved as dirt.ico next to the exe)
    // ======================================================================
    static class DirtIcon
    {
        public static readonly string IconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dirt.ico");
        static ImageSource cached;

        public static BitmapSource Create(int size)
        {
            Color[] dirt = new Color[]
            {
                Color.FromRgb(134, 96, 67), Color.FromRgb(121, 85, 58),
                Color.FromRgb(150, 109, 76), Color.FromRgb(104, 71, 47)
            };
            Color[] grass = new Color[]
            {
                Color.FromRgb(92, 168, 56), Color.FromRgb(78, 148, 46), Color.FromRgb(110, 186, 68)
            };
            int grid = 16;
            int grassRows = Math.Max(2, grid / 4);
            byte[] px = new byte[size * size * 4];
            int seed = 1337;
            for (int gy = 0; gy < grid; gy++)
            {
                for (int gx = 0; gx < grid; gx++)
                {
                    seed = (seed * 1103515245 + 12345) & 0x7fffffff;
                    Color c;
                    if (gy < grassRows || (gy == grassRows && (seed % 3 == 0) && (gx % 2 == 0)))
                        c = grass[seed % grass.Length];
                    else
                        c = dirt[seed % dirt.Length];

                    int x0 = gx * size / grid;
                    int x1 = (gx + 1) * size / grid;
                    int y0 = gy * size / grid;
                    int y1 = (gy + 1) * size / grid;
                    for (int y = y0; y < y1; y++)
                    {
                        for (int x = x0; x < x1; x++)
                        {
                            int o = (y * size + x) * 4;
                            px[o] = c.B;
                            px[o + 1] = c.G;
                            px[o + 2] = c.R;
                            px[o + 3] = 255;
                        }
                    }
                }
            }
            BitmapSource bs = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, px, size * 4);
            bs.Freeze();
            return bs;
        }

        static string EnsureIconFile()
        {
            try
            {
                if (File.Exists(IconPath)) return IconPath;
                int[] sizes = new int[] { 16, 32, 48, 256 };
                List<byte[]> frames = new List<byte[]>();
                foreach (int sz in sizes)
                {
                    PngBitmapEncoder enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(Create(sz)));
                    using (MemoryStream ms = new MemoryStream())
                    {
                        enc.Save(ms);
                        frames.Add(ms.ToArray());
                    }
                }

                using (FileStream fs = new FileStream(IconPath, FileMode.Create, FileAccess.Write))
                using (BinaryWriter bw = new BinaryWriter(fs))
                {
                    bw.Write((ushort)0);
                    bw.Write((ushort)1);
                    bw.Write((ushort)frames.Count);
                    int offset = 6 + (16 * frames.Count);
                    for (int i = 0; i < frames.Count; i++)
                    {
                        int sz = sizes[i] >= 256 ? 0 : sizes[i];
                        bw.Write((byte)sz);
                        bw.Write((byte)sz);
                        bw.Write((byte)0);
                        bw.Write((byte)0);
                        bw.Write((ushort)1);
                        bw.Write((ushort)32);
                        bw.Write((uint)frames[i].Length);
                        bw.Write((uint)offset);
                        offset += frames[i].Length;
                    }
                    foreach (byte[] f in frames) bw.Write(f);
                }
                return IconPath;
            }
            catch
            {
                return null;
            }
        }

        public static ImageSource Load()
        {
            if (cached != null) return cached;
            try
            {
                string path = EnsureIconFile();
                if (path != null && File.Exists(path))
                {
                    BitmapDecoder dec = BitmapDecoder.Create(new Uri(path, UriKind.Absolute),
                        BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    BitmapFrame best = null;
                    foreach (BitmapFrame f in dec.Frames)
                        if (best == null || f.PixelWidth > best.PixelWidth) best = f;
                    if (best != null)
                    {
                        if (best.CanFreeze) best.Freeze();
                        cached = best;
                        return cached;
                    }
                }
            }
            catch { }
            cached = Create(64);
            return cached;
        }
    }

    // ======================================================================
    //  THEME
    // ======================================================================
    static class T
    {
        public static readonly Color BgC = Color.FromRgb(0x0A, 0x0D, 0x14);
        public static readonly Color SurfaceC = Color.FromRgb(0x11, 0x16, 0x21);
        public static readonly Color CardC = Color.FromRgb(0x17, 0x1D, 0x2C);
        public static readonly Color CardHiC = Color.FromRgb(0x21, 0x2A, 0x3F);
        public static readonly Color InputC = Color.FromRgb(0x0D, 0x12, 0x1C);
        public static readonly Color LineC = Color.FromArgb(0x55, 0x6B, 0x7A, 0xA3);
        public static readonly Color TextC = Color.FromRgb(0xF1, 0xF4, 0xFA);
        public static readonly Color MutedC = Color.FromRgb(0x8B, 0x96, 0xB0);
        public static readonly Color AccentC = Color.FromRgb(0x34, 0xD3, 0x99);
        public static readonly Color Accent2C = Color.FromRgb(0x38, 0xBD, 0xF8);
        public static readonly Color DangerC = Color.FromRgb(0xF4, 0x63, 0x63);
        public static readonly Color WarnC = Color.FromRgb(0xFB, 0xBF, 0x24);
        public static readonly Color OffC = Color.FromRgb(0x3A, 0x45, 0x60);

        static SolidColorBrush Fz(Color c)
        {
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public static readonly SolidColorBrush Text = Fz(TextC);
        public static readonly SolidColorBrush Muted = Fz(MutedC);
        public static readonly SolidColorBrush Accent = Fz(AccentC);
        public static readonly SolidColorBrush Line = Fz(LineC);
        public static readonly SolidColorBrush Danger = Fz(DangerC);
        public static readonly SolidColorBrush Warn = Fz(WarnC);

        public static readonly FontFamily Font = new FontFamily("Segoe UI Variable Display, Segoe UI");

        // a brush that can be animated
        public static SolidColorBrush Br(Color c)
        {
            return new SolidColorBrush(c);
        }

        public static LinearGradientBrush AccentGrad()
        {
            LinearGradientBrush g = new LinearGradientBrush();
            g.StartPoint = new Point(0, 0);
            g.EndPoint = new Point(1, 1);
            g.GradientStops.Add(new GradientStop(AccentC, 0));
            g.GradientStops.Add(new GradientStop(Accent2C, 1));
            return g;
        }

        public static LinearGradientBrush DangerGrad()
        {
            LinearGradientBrush g = new LinearGradientBrush();
            g.StartPoint = new Point(0, 0);
            g.EndPoint = new Point(1, 1);
            g.GradientStops.Add(new GradientStop(Color.FromRgb(0xF8, 0x71, 0x71), 0));
            g.GradientStops.Add(new GradientStop(Color.FromRgb(0xDC, 0x3C, 0x5A), 1));
            return g;
        }

        public static LinearGradientBrush CardGrad()
        {
            LinearGradientBrush g = new LinearGradientBrush();
            g.StartPoint = new Point(0, 0);
            g.EndPoint = new Point(0, 1);
            g.GradientStops.Add(new GradientStop(Color.FromRgb(0x1B, 0x22, 0x34), 0));
            g.GradientStops.Add(new GradientStop(Color.FromRgb(0x12, 0x17, 0x24), 1));
            return g;
        }

        public static DropShadowEffect Shadow(Color c, double blur, double opacity, double depth)
        {
            DropShadowEffect e = new DropShadowEffect();
            e.Color = c;
            e.BlurRadius = blur;
            e.Opacity = opacity;
            e.ShadowDepth = depth;
            e.Direction = 270;
            return e;
        }
    }

    // ======================================================================
    //  ANIMATION HELPERS
    // ======================================================================
    static class Anim
    {
        public static readonly CubicEase Out = MakeCubic(EasingMode.EaseOut);
        public static readonly CubicEase InOut = MakeCubic(EasingMode.EaseInOut);
        public static readonly BackEase Back = MakeBack();

        static CubicEase MakeCubic(EasingMode mode)
        {
            CubicEase e = new CubicEase();
            e.EasingMode = mode;
            return e;
        }

        static BackEase MakeBack()
        {
            BackEase e = new BackEase();
            e.EasingMode = EasingMode.EaseOut;
            e.Amplitude = 0.35;
            return e;
        }

        // Every animated element gets [Scale, Translate] as its render transform.
        public static TransformGroup Xf(UIElement e)
        {
            TransformGroup g = e.RenderTransform as TransformGroup;
            if (g == null || g.Children.Count != 2 || !(g.Children[0] is ScaleTransform) || !(g.Children[1] is TranslateTransform))
            {
                g = new TransformGroup();
                g.Children.Add(new ScaleTransform(1, 1));
                g.Children.Add(new TranslateTransform(0, 0));
                e.RenderTransform = g;
                e.RenderTransformOrigin = new Point(0.5, 0.5);
            }
            return g;
        }

        public static ScaleTransform Scale(UIElement e)
        {
            return (ScaleTransform)Xf(e).Children[0];
        }

        public static TranslateTransform Move(UIElement e)
        {
            return (TranslateTransform)Xf(e).Children[1];
        }

        public static void To(IAnimatable target, DependencyProperty prop, double to, int ms, IEasingFunction ease, int delayMs, bool release)
        {
            DoubleAnimation a = new DoubleAnimation();
            a.To = to;
            a.Duration = new Duration(TimeSpan.FromMilliseconds(ms));
            a.EasingFunction = ease != null ? ease : (IEasingFunction)Out;
            if (delayMs > 0) a.BeginTime = TimeSpan.FromMilliseconds(delayMs);
            if (release)
            {
                DependencyObject d = target as DependencyObject;
                a.Completed += delegate
                {
                    target.BeginAnimation(prop, null);
                    if (d != null) d.SetValue(prop, to);
                };
            }
            target.BeginAnimation(prop, a);
        }

        public static void To(IAnimatable target, DependencyProperty prop, double to, int ms)
        {
            To(target, prop, to, ms, null, 0, false);
        }

        public static void ColorTo(SolidColorBrush b, Color to, int ms)
        {
            ColorAnimation a = new ColorAnimation();
            a.To = to;
            a.Duration = new Duration(TimeSpan.FromMilliseconds(ms));
            a.EasingFunction = Out;
            b.BeginAnimation(SolidColorBrush.ColorProperty, a);
        }

        public static void Loop(IAnimatable target, DependencyProperty prop, double from, double to, double seconds, bool reverse)
        {
            DoubleAnimation a = new DoubleAnimation(from, to, new Duration(TimeSpan.FromSeconds(seconds)));
            a.RepeatBehavior = RepeatBehavior.Forever;
            a.AutoReverse = reverse;
            if (reverse) a.EasingFunction = InOut;
            target.BeginAnimation(prop, a);
        }

        // fade + slide up
        public static void FadeIn(UIElement e, int delayMs, double dy, int ms)
        {
            e.Opacity = 0;
            TranslateTransform t = Move(e);
            t.Y = dy;
            To(e, UIElement.OpacityProperty, 1, ms, Out, delayMs, true);
            To(t, TranslateTransform.YProperty, 0, ms, Out, delayMs, true);
        }

        public static void Shake(UIElement e)
        {
            DoubleAnimationUsingKeyFrames a = new DoubleAnimationUsingKeyFrames();
            double[] xs = new double[] { -10, 10, -7, 7, -3, 0 };
            for (int i = 0; i < xs.Length; i++)
                a.KeyFrames.Add(new LinearDoubleKeyFrame(xs[i], KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60 * (i + 1)))));
            Move(e).BeginAnimation(TranslateTransform.XProperty, a);
        }
    }

    // ======================================================================
    //  ICONS (vector, drawn on a 24x24 grid)
    // ======================================================================
    static class Icons
    {
        public const string Plus = "M12,5 L12,19 M5,12 L19,12";
        public const string Close = "M6,6 L18,18 M18,6 L6,18";
        public const string Minimize = "M6,12 L18,12";
        public const string Play = "F:M8,5 L19,12 L8,19 Z";
        public const string Search = "M4,10.5 A6.5,6.5 0 1 0 17,10.5 A6.5,6.5 0 1 0 4,10.5 M15.2,15.2 L20,20";
        public const string Check = "M5,12.5 L10,17.5 L19,7";
        public const string ChevronLeft = "M15,5 L8,12 L15,19";
        public const string ChevronRight = "M9,5 L16,12 L9,19";
        public const string ChevronDown = "M6,9 L12,15 L18,9";
        public const string Edit = "M4,20 L8,19 L19,8 L16,5 L5,16 Z";
        public const string Trash = "M5,7 L19,7 M9,7 L9,4 L15,4 L15,7 M7,7 L8,20 L16,20 L17,7";
        public const string Download = "M12,4 L12,15 M7,10 L12,15 L17,10 M5,20 L19,20";
        public const string User = "M12,12 A4,4 0 1 0 12.01,12 M5,20 C5,15 19,15 19,20";
        public const string Lock = "M7,11 L17,11 L17,20 L7,20 Z M9,11 L9,8 A3,3 0 0 1 15,8 L15,11";

        // A "F:" prefix means a filled shape. Pass a brush you keep, to recolor it later.
        public static FrameworkElement Make(string data, double size, Brush brush, double thickness)
        {
            bool fill = data.StartsWith("F:");
            if (fill) data = data.Substring(2);

            System.Windows.Shapes.Path p = new System.Windows.Shapes.Path();
            p.Data = Geometry.Parse(data);
            p.Stroke = brush;
            p.StrokeThickness = thickness;
            p.StrokeLineJoin = PenLineJoin.Round;
            p.StrokeStartLineCap = PenLineCap.Round;
            p.StrokeEndLineCap = PenLineCap.Round;
            if (fill) p.Fill = brush;

            Canvas c = new Canvas();
            c.Width = 24;
            c.Height = 24;
            c.Children.Add(p);

            Viewbox v = new Viewbox();
            v.Width = size;
            v.Height = size;
            v.Child = c;
            v.IsHitTestVisible = false;
            return v;
        }
    }

    // ======================================================================
    //  SMALL UI HELPERS
    // ======================================================================
    static class Ui
    {
        public static TextBlock Txt(string text, double size, Brush color, bool bold)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.FontSize = size;
            t.Foreground = color;
            if (bold) t.FontWeight = FontWeights.SemiBold;
            return t;
        }

        // small uppercase caption
        public static TextBlock Cap(string text)
        {
            TextBlock t = Txt(text.ToUpperInvariant(), 11, T.Muted, true);
            t.Margin = new Thickness(2, 0, 0, 8);
            return t;
        }

        public static Border Panel(double radius)
        {
            Border b = new Border();
            b.CornerRadius = new CornerRadius(radius);
            b.Background = T.Br(Color.FromArgb(0xE6, 0x12, 0x17, 0x23));
            b.BorderBrush = T.Line;
            b.BorderThickness = new Thickness(1);
            return b;
        }

        // background that fades between two colors on hover, optional lift
        public static SolidColorBrush Hoverable(Border b, Color rest, Color hover, double lift)
        {
            SolidColorBrush br = T.Br(rest);
            b.Background = br;
            Anim.Xf(b);
            b.MouseEnter += delegate
            {
                Anim.ColorTo(br, hover, 160);
                if (lift != 0) Anim.To(Anim.Move(b), TranslateTransform.YProperty, -lift, 170);
            };
            b.MouseLeave += delegate
            {
                Anim.ColorTo(br, rest, 240);
                if (lift != 0) Anim.To(Anim.Move(b), TranslateTransform.YProperty, 0, 240);
            };
            return br;
        }

        public static StackPanel Field(string caption, UIElement box)
        {
            StackPanel s = new StackPanel();
            s.Margin = new Thickness(0, 0, 0, 16);
            s.Children.Add(Cap(caption));
            s.Children.Add(box);
            return s;
        }

        // loads a picture from a web address (null if it can't be decoded)
        public static async Task<BitmapSource> LoadImageAsync(string url)
        {
            byte[] bytes = await ModrinthApi.DownloadBytesAsync(url);
            if (bytes == null || bytes.Length < 12) return null;
            try
            {
                using (MemoryStream ms = new MemoryStream(bytes))
                {
                    BitmapDecoder dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    if (dec.Frames.Count == 0) return null;
                    BitmapSource f = dec.Frames[0];
                    if (f.CanFreeze) f.Freeze();
                    return f;
                }
            }
            catch
            {
                return null;
            }
        }
    }

    // ======================================================================
    //  FxButton - animated button
    // ======================================================================
    enum BtnKind { Primary, Secondary, Ghost, Danger }

    class FxButton : Border
    {
        public event RoutedEventHandler Click;

        readonly BtnKind kind;
        readonly Border overlay;
        readonly TextBlock label;
        readonly StackPanel row;
        readonly SolidColorBrush textBrush;
        readonly DropShadowEffect glow;
        readonly double fontSize;
        Color restText;
        FrameworkElement iconEl;
        bool pressed;

        public FxButton(string text, BtnKind kind, string iconData, double fontSize)
        {
            this.kind = kind;
            this.fontSize = fontSize;
            CornerRadius = new CornerRadius(12);
            Cursor = Cursors.Hand;
            SnapsToDevicePixels = true;

            Color tc = T.TextC;
            if (kind == BtnKind.Primary)
            {
                Background = T.AccentGrad();
                tc = Color.FromRgb(0x04, 0x16, 0x14);
                glow = T.Shadow(T.AccentC, 22, 0.0, 0);
            }
            else if (kind == BtnKind.Danger)
            {
                Background = T.DangerGrad();
                tc = Colors.White;
                glow = T.Shadow(T.DangerC, 22, 0.0, 0);
            }
            else if (kind == BtnKind.Secondary)
            {
                Background = T.Br(Color.FromRgb(0x23, 0x2C, 0x43));
            }
            else
            {
                Background = T.Br(Color.FromArgb(0, 0xFF, 0xFF, 0xFF));
                tc = T.MutedC;
            }
            restText = tc;
            textBrush = T.Br(tc);

            overlay = new Border();
            overlay.Background = Brushes.White;
            overlay.Opacity = 0;
            overlay.IsHitTestVisible = false;
            overlay.CornerRadius = new CornerRadius(12);

            label = new TextBlock();
            label.Text = text ?? "";
            label.FontSize = fontSize;
            label.FontWeight = FontWeights.SemiBold;
            label.Foreground = textBrush;
            label.VerticalAlignment = VerticalAlignment.Center;

            row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.HorizontalAlignment = HorizontalAlignment.Center;
            row.VerticalAlignment = VerticalAlignment.Center;
            row.Margin = new Thickness(20, 11, 20, 11);
            row.Children.Add(label);
            if (iconData != null) SetIcon(iconData);
            UpdateGap();

            Grid g = new Grid();
            g.Children.Add(overlay);
            g.Children.Add(row);
            Child = g;

            Anim.Xf(this);
            IsEnabledChanged += delegate
            {
                Anim.To(this, UIElement.OpacityProperty, IsEnabled ? 1.0 : 0.45, 160);
                Cursor = IsEnabled ? Cursors.Hand : Cursors.Arrow;
            };
        }

        public string Text
        {
            get { return label.Text; }
            set { label.Text = value ?? ""; UpdateGap(); }
        }

        public void SetPad(Thickness t)
        {
            row.Margin = t;
        }

        public void SetIcon(string data)
        {
            if (iconEl != null) row.Children.Remove(iconEl);
            iconEl = Icons.Make(data, fontSize + 4, textBrush, 2.2);
            iconEl.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Insert(0, iconEl);
            UpdateGap();
        }

        void UpdateGap()
        {
            bool hasText = label.Text.Length > 0;
            label.Margin = (iconEl != null && hasText) ? new Thickness(9, 0, 0, 0) : new Thickness(0);
        }

        public void SetRestTextColor(Color c)
        {
            restText = c;
            Anim.ColorTo(textBrush, (kind == BtnKind.Ghost && IsMouseOver) ? T.TextC : c, 200);
        }

        public void PerformClick()
        {
            if (IsEnabled) Raise();
        }

        void Raise()
        {
            if (Click != null) Click(this, new RoutedEventArgs());
        }

        void ScaleTo(double s, int ms)
        {
            ScaleTransform st = Anim.Scale(this);
            Anim.To(st, ScaleTransform.ScaleXProperty, s, ms);
            Anim.To(st, ScaleTransform.ScaleYProperty, s, ms);
        }

        protected override void OnMouseEnter(MouseEventArgs e)
        {
            base.OnMouseEnter(e);
            if (!IsEnabled) return;
            Anim.To(overlay, UIElement.OpacityProperty, (kind == BtnKind.Primary || kind == BtnKind.Danger) ? 0.16 : 0.08, 130);
            ScaleTo(pressed ? 0.97 : 1.03, 150);
            if (glow != null)
            {
                Effect = glow;
                Anim.To(glow, DropShadowEffect.OpacityProperty, 0.7, 180);
            }
            if (kind == BtnKind.Ghost) Anim.ColorTo(textBrush, T.TextC, 140);
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            Anim.To(overlay, UIElement.OpacityProperty, 0, 180);
            ScaleTo(1.0, 180);
            if (glow != null)
            {
                DoubleAnimation ga = new DoubleAnimation();
                ga.To = 0.0;
                ga.Duration = new Duration(TimeSpan.FromMilliseconds(220));
                ga.Completed += delegate { if (!IsMouseOver) Effect = null; };
                glow.BeginAnimation(DropShadowEffect.OpacityProperty, ga);
            }
            if (kind == BtnKind.Ghost) Anim.ColorTo(textBrush, restText, 200);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (!IsEnabled) return;
            pressed = true;
            CaptureMouse();
            ScaleTo(0.96, 90);
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!pressed) return;
            pressed = false;
            ReleaseMouseCapture();
            Point p = e.GetPosition(this);
            bool inside = p.X >= 0 && p.Y >= 0 && p.X <= ActualWidth && p.Y <= ActualHeight;
            ScaleTo(inside ? 1.03 : 1.0, 140);
            if (inside && IsEnabled) Raise();
            e.Handled = true;
        }
    }

    // ======================================================================
    //  FxToggle - sliding on/off switch
    // ======================================================================
    class FxToggle : Border
    {
        public event EventHandler Toggled;

        readonly SolidColorBrush track;
        readonly Border thumb;
        readonly TranslateTransform tt;
        bool on;

        public FxToggle()
        {
            Width = 46;
            Height = 26;
            CornerRadius = new CornerRadius(13);
            Cursor = Cursors.Hand;
            track = T.Br(T.OffC);
            Background = track;

            thumb = new Border();
            thumb.Width = 20;
            thumb.Height = 20;
            thumb.CornerRadius = new CornerRadius(10);
            thumb.Background = Brushes.White;
            thumb.HorizontalAlignment = HorizontalAlignment.Left;
            thumb.VerticalAlignment = VerticalAlignment.Center;
            thumb.Margin = new Thickness(3, 0, 0, 0);
            tt = new TranslateTransform(0, 0);
            thumb.RenderTransform = tt;
            Child = thumb;
        }

        public bool IsOn
        {
            get { return on; }
            set { SetOn(value, false); }
        }

        public void SetOn(bool value, bool animate)
        {
            on = value;
            double x = on ? 20 : 0;
            Color c = on ? T.AccentC : T.OffC;
            if (animate)
            {
                Anim.To(tt, TranslateTransform.XProperty, x, 240, Anim.Back, 0, false);
                Anim.ColorTo(track, c, 220);
            }
            else
            {
                tt.BeginAnimation(TranslateTransform.XProperty, null);
                tt.X = x;
                track.BeginAnimation(SolidColorBrush.ColorProperty, null);
                track.Color = c;
            }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!IsEnabled) return;
            SetOn(!on, true);
            if (Toggled != null) Toggled(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    // ======================================================================
    //  FxTextBox - input with focus glow, watermark, optional icon
    // ======================================================================
    class FxTextBox : Border
    {
        public event EventHandler TextChanged;

        readonly TextBox tb;
        readonly PasswordBox pb;
        readonly TextBlock hint;
        readonly SolidColorBrush border;
        readonly DropShadowEffect glow;
        bool focused;

        public FxTextBox(string watermark, bool password, bool multiline, string iconData)
        {
            CornerRadius = new CornerRadius(12);
            Background = T.Br(T.InputC);
            BorderThickness = new Thickness(1);
            border = T.Br(T.LineC);
            BorderBrush = border;
            glow = T.Shadow(T.AccentC, 18, 0.0, 0);
            if (!multiline) MinHeight = 44;

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            if (iconData != null)
            {
                FrameworkElement ic = Icons.Make(iconData, 18, T.Muted, 2.2);
                ic.Margin = new Thickness(14, multiline ? 14 : 0, 0, 0);
                ic.VerticalAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center;
                g.Children.Add(ic);
            }

            Grid host = new Grid();
            host.Margin = new Thickness(14, multiline ? 10 : 0, 14, multiline ? 10 : 0);
            Grid.SetColumn(host, 1);

            hint = new TextBlock();
            hint.Text = watermark ?? "";
            hint.Foreground = T.Muted;
            hint.FontSize = 14;
            hint.IsHitTestVisible = false;
            hint.VerticalAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center;
            hint.Margin = new Thickness(0, multiline ? 2 : 0, 0, 0);

            Control input;
            if (password)
            {
                pb = new PasswordBox();
                input = pb;
            }
            else
            {
                tb = new TextBox();
                input = tb;
                if (multiline)
                {
                    tb.AcceptsReturn = true;
                    tb.TextWrapping = TextWrapping.NoWrap;
                    tb.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                    tb.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                    tb.FontFamily = new FontFamily("Consolas");
                    tb.FontSize = 12.5;
                }
            }
            input.Background = Brushes.Transparent;
            input.BorderThickness = new Thickness(0);
            input.Foreground = T.Text;
            input.Padding = new Thickness(0);
            if (!multiline || password) input.FontSize = 14;
            input.VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center;
            input.VerticalAlignment = multiline ? VerticalAlignment.Stretch : VerticalAlignment.Center;
            input.FocusVisualStyle = null;
            if (tb != null) { tb.CaretBrush = T.Accent; tb.SelectionBrush = T.Accent; }
            if (pb != null) { pb.CaretBrush = T.Accent; pb.SelectionBrush = T.Accent; }

            host.Children.Add(hint);
            host.Children.Add(input);
            g.Children.Add(host);
            Child = g;

            if (tb != null) tb.TextChanged += delegate { Changed(); };
            if (pb != null) pb.PasswordChanged += delegate { Changed(); };

            input.GotKeyboardFocus += delegate
            {
                focused = true;
                Effect = glow;
                Anim.ColorTo(border, T.AccentC, 160);
                Anim.To(glow, DropShadowEffect.OpacityProperty, 0.35, 200);
            };
            input.LostKeyboardFocus += delegate
            {
                focused = false;
                Anim.ColorTo(border, T.LineC, 220);
                DoubleAnimation ga = new DoubleAnimation();
                ga.To = 0.0;
                ga.Duration = new Duration(TimeSpan.FromMilliseconds(240));
                ga.Completed += delegate { if (!focused) Effect = null; };
                glow.BeginAnimation(DropShadowEffect.OpacityProperty, ga);
            };
            MouseLeftButtonDown += delegate { FocusInput(); };
        }

        void Changed()
        {
            hint.Visibility = Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (TextChanged != null) TextChanged(this, EventArgs.Empty);
        }

        public string Text
        {
            get { return pb != null ? pb.Password : tb.Text; }
            set
            {
                if (pb != null) pb.Password = value ?? "";
                else tb.Text = value ?? "";
                hint.Visibility = Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        public bool IsReadOnly
        {
            set { if (tb != null) tb.IsReadOnly = value; }
        }

        public void FocusInput()
        {
            if (pb != null) pb.Focus();
            else tb.Focus();
        }
    }

    // ======================================================================
    //  FxCombo - dropdown with a animated popup list (optional search box)
    // ======================================================================
    class FxCombo : Border
    {
        public event EventHandler SelectionChanged;

        readonly List<string> items = new List<string>();
        int sel = -1;
        readonly TextBlock text;
        readonly Popup popup;
        readonly Border popCard;
        readonly StackPanel popList;
        readonly SolidColorBrush bg;
        readonly SolidColorBrush border;
        FxTextBox searchBox;
        bool searchable;
        DateTime closedAt = DateTime.MinValue;

        public FxCombo()
        {
            CornerRadius = new CornerRadius(12);
            Height = 44;
            BorderThickness = new Thickness(1);
            bg = T.Br(T.InputC);
            Background = bg;
            border = T.Br(T.LineC);
            BorderBrush = border;
            Cursor = Cursors.Hand;

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            text = Ui.Txt("", 14, T.Text, false);
            text.VerticalAlignment = VerticalAlignment.Center;
            text.Margin = new Thickness(14, 0, 8, 0);
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            FrameworkElement chev = Icons.Make(Icons.ChevronDown, 16, T.Muted, 2.4);
            chev.Margin = new Thickness(0, 0, 14, 0);
            chev.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(chev, 1);
            g.Children.Add(text);
            g.Children.Add(chev);
            Child = g;

            popList = new StackPanel();
            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            sv.MaxHeight = 280;
            sv.Content = popList;

            popCard = new Border();
            popCard.Background = T.Br(Color.FromRgb(0x1A, 0x21, 0x33));
            popCard.BorderBrush = T.Line;
            popCard.BorderThickness = new Thickness(1);
            popCard.CornerRadius = new CornerRadius(12);
            popCard.Padding = new Thickness(6);
            popCard.Margin = new Thickness(14);
            popCard.Child = sv;
            Anim.Xf(popCard);

            popup = new Popup();
            popup.PlacementTarget = this;
            popup.Placement = PlacementMode.Bottom;
            popup.StaysOpen = false;
            popup.AllowsTransparency = true;
            popup.PopupAnimation = PopupAnimation.None;
            popup.Child = popCard;
            popup.Closed += delegate
            {
                closedAt = DateTime.UtcNow;
                Anim.ColorTo(border, T.LineC, 180);
            };

            MouseEnter += delegate { if (IsEnabled) Anim.ColorTo(bg, Color.FromRgb(0x14, 0x1A, 0x28), 140); };
            MouseLeave += delegate { Anim.ColorTo(bg, T.InputC, 200); };
            IsEnabledChanged += delegate { Anim.To(this, UIElement.OpacityProperty, IsEnabled ? 1.0 : 0.5, 160); };
        }

        // turns on a search box at the top of the list (for long lists)
        public bool Searchable
        {
            get { return searchable; }
            set { searchable = value; }
        }

        public int Count { get { return items.Count; } }

        public int SelectedIndex
        {
            get { return sel; }
            set
            {
                int v = (value >= 0 && value < items.Count) ? value : -1;
                bool changed = v != sel;
                sel = v;
                text.Text = sel >= 0 ? items[sel] : "";
                if (changed && SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
            }
        }

        public string SelectedItem
        {
            get { return sel >= 0 ? items[sel] : null; }
        }

        public int IndexOf(string s)
        {
            return items.IndexOf(s);
        }

        // replaces the list without raising SelectionChanged
        public void SetItems(IEnumerable<string> src)
        {
            items.Clear();
            items.AddRange(src);
            sel = -1;
            text.Text = "";
        }

        public void SelectQuietly(int index)
        {
            sel = (index >= 0 && index < items.Count) ? index : -1;
            text.Text = sel >= 0 ? items[sel] : "";
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!IsEnabled) return;
            if ((DateTime.UtcNow - closedAt).TotalMilliseconds < 220) return;   // the click that just closed it
            OpenList();
            e.Handled = true;
        }

        void OpenList()
        {
            if (items.Count == 0) return;
            BuildRows("");
            popCard.Width = ActualWidth + 28;
            popup.HorizontalOffset = -14;
            popup.VerticalOffset = -8;
            popCard.Opacity = 0;
            Anim.Move(popCard).Y = -8;
            popup.IsOpen = true;
            Anim.To(popCard, UIElement.OpacityProperty, 1, 170, Anim.Out, 0, true);
            Anim.To(Anim.Move(popCard), TranslateTransform.YProperty, 0, 220, Anim.Out, 0, true);
            Anim.ColorTo(border, T.AccentC, 160);
            if (searchBox != null) searchBox.FocusInput();
        }

        void BuildRows(string filter)
        {
            if (searchable && searchBox == null)
            {
                searchBox = new FxTextBox("Search...", false, false, Icons.Search);
                searchBox.Margin = new Thickness(2, 2, 2, 8);
                searchBox.TextChanged += delegate { BuildRows(searchBox.Text); };
            }

            popList.Children.Clear();
            if (searchBox != null) popList.Children.Add(searchBox);

            string f = (filter ?? "").Trim();
            int shown = 0;
            for (int i = 0; i < items.Count; i++)
            {
                if (f.Length > 0 && items[i].IndexOf(f, StringComparison.OrdinalIgnoreCase) < 0) continue;
                popList.Children.Add(MakeRow(i));
                shown++;
            }
            if (shown == 0)
            {
                TextBlock none = Ui.Txt("No matches", 13, T.Muted, false);
                none.Margin = new Thickness(12, 8, 12, 8);
                popList.Children.Add(none);
            }
        }

        Border MakeRow(int index)
        {
            Border r = new Border();
            r.CornerRadius = new CornerRadius(8);
            r.Padding = new Thickness(12, 9, 12, 9);
            r.Cursor = Cursors.Hand;
            SolidColorBrush rb = T.Br(Color.FromArgb(0, 0xFF, 0xFF, 0xFF));
            r.Background = rb;
            TextBlock t = Ui.Txt(items[index], 14, index == sel ? T.Accent : T.Text, index == sel);
            t.TextTrimming = TextTrimming.CharacterEllipsis;
            r.Child = t;
            r.MouseEnter += delegate { Anim.ColorTo(rb, Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), 110); };
            r.MouseLeave += delegate { Anim.ColorTo(rb, Color.FromArgb(0, 0xFF, 0xFF, 0xFF), 160); };
            int idx = index;
            r.MouseLeftButtonUp += delegate
            {
                popup.IsOpen = false;
                SelectedIndex = idx;
            };
            return r;
        }
    }

    // ======================================================================
    //  FxProgress - progress bar with a moving shine
    // ======================================================================
    class FxProgress : Border
    {
        readonly ScaleTransform st;
        readonly TranslateTransform tt;
        double val;
        bool shining;

        public FxProgress()
        {
            Height = 10;
            CornerRadius = new CornerRadius(5);
            Background = T.Br(Color.FromRgb(0x1C, 0x24, 0x36));
            ClipToBounds = true;

            Border fill = new Border();
            fill.CornerRadius = new CornerRadius(5);
            fill.Background = T.AccentGrad();
            fill.HorizontalAlignment = HorizontalAlignment.Stretch;
            fill.ClipToBounds = true;
            st = new ScaleTransform(0, 1);
            fill.RenderTransform = st;
            fill.RenderTransformOrigin = new Point(0, 0.5);

            Border shine = new Border();
            shine.Width = 70;
            shine.HorizontalAlignment = HorizontalAlignment.Left;
            shine.IsHitTestVisible = false;
            LinearGradientBrush sg = new LinearGradientBrush();
            sg.StartPoint = new Point(0, 0);
            sg.EndPoint = new Point(1, 0);
            sg.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0));
            sg.GradientStops.Add(new GradientStop(Color.FromArgb(0x70, 255, 255, 255), 0.5));
            sg.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1));
            shine.Background = sg;
            tt = new TranslateTransform();
            shine.RenderTransform = tt;
            fill.Child = shine;
            Child = fill;

            Unloaded += delegate { StopShine(); };
        }

        void StartShine()
        {
            if (shining) return;
            shining = true;
            Anim.Loop(tt, TranslateTransform.XProperty, -70, Math.Max(160, ActualWidth), 1.6, false);
        }

        void StopShine()
        {
            if (!shining) return;
            shining = false;
            tt.BeginAnimation(TranslateTransform.XProperty, null);
        }

        public double Value
        {
            get { return val; }
            set
            {
                val = Math.Max(0.0, Math.Min(1.0, value));
                Anim.To(st, ScaleTransform.ScaleXProperty, val, 240);
                if (val > 0.0 && val < 1.0) StartShine();
                else StopShine();
            }
        }
    }

    // ======================================================================
    //  Spinner - rotating arc for "loading"
    // ======================================================================
    class Spinner : Grid
    {
        public Spinner(double size)
        {
            Width = size;
            Height = size;
            System.Windows.Shapes.Ellipse e = new System.Windows.Shapes.Ellipse();
            e.Stroke = T.Accent;
            e.StrokeThickness = 3;
            e.StrokeDashArray = new DoubleCollection(new double[] { 5, 10 });
            e.StrokeDashCap = PenLineCap.Round;
            e.Margin = new Thickness(2);
            Children.Add(e);
            RotateTransform rt = new RotateTransform(0);
            RenderTransform = rt;
            RenderTransformOrigin = new Point(0.5, 0.5);
            Anim.Loop(rt, RotateTransform.AngleProperty, 0, 360, 0.9, false);
            Unloaded += delegate { rt.BeginAnimation(RotateTransform.AngleProperty, null); };
        }
    }

    // ======================================================================
    //  FxWindow - base of every dialog (rounded, shadow, animated open/close)
    // ======================================================================
    class FxWindow : Window
    {
        protected Border card;
        protected Grid bodyHost;
        protected StackPanel footer;
        protected FxButton defaultButton;
        TextBlock titleText;
        bool closing;

        public FxWindow(string title, double width, double height, bool showCloseButton)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = false;
            Background = new SolidColorBrush(T.BgC);
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            FontFamily = T.Font;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            Icon = DirtIcon.Load();
            Title = title;

            Rect wa = SystemParameters.WorkArea;
            Width = Math.Min(width, wa.Width - 8);
            Height = Math.Min(height, wa.Height - 8);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            Grid root = new Grid();

            card = new Border();
            card.Background = T.CardGrad();
            card.BorderBrush = T.Line;
            card.BorderThickness = new Thickness(1);
            Anim.Xf(card);

            Grid inner = new Grid();
            inner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(58) });
            inner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            inner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            Grid bar = new Grid();
            bar.Background = Brushes.Transparent;
            titleText = Ui.Txt(title, 15, T.Text, true);
            titleText.Margin = new Thickness(26, 0, 0, 0);
            titleText.VerticalAlignment = VerticalAlignment.Center;
            bar.Children.Add(titleText);
            if (showCloseButton)
            {
                FxButton x = new FxButton("", BtnKind.Ghost, Icons.Close, 13);
                x.SetPad(new Thickness(9, 8, 9, 8));
                x.HorizontalAlignment = HorizontalAlignment.Right;
                x.VerticalAlignment = VerticalAlignment.Center;
                x.Margin = new Thickness(0, 0, 14, 0);
                x.Click += delegate { Finish(false); };
                bar.Children.Add(x);
            }
            bar.MouseLeftButtonDown += delegate (object s, MouseButtonEventArgs e)
            {
                if (e.ButtonState == MouseButtonState.Pressed)
                {
                    try { DragMove(); } catch { }
                }
            };
            Grid.SetRow(bar, 0);

            bodyHost = new Grid();
            bodyHost.Margin = new Thickness(26, 0, 26, 8);
            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            sv.Content = bodyHost;
            Grid.SetRow(sv, 1);

            footer = new StackPanel();
            footer.Orientation = Orientation.Horizontal;
            footer.HorizontalAlignment = HorizontalAlignment.Right;
            footer.Margin = new Thickness(26, 10, 26, 22);
            Grid.SetRow(footer, 2);

            inner.Children.Add(bar);
            inner.Children.Add(sv);
            inner.Children.Add(footer);
            card.Child = inner;
            root.Children.Add(card);
            Content = root;

            Loaded += delegate { PlayOpen(); };
            PreviewKeyDown += OnKeys;
            Closing += delegate (object s, System.ComponentModel.CancelEventArgs e)
            {
                if (!closing && !CanClose()) e.Cancel = true;
            };
        }

        // dialogs that are busy (downloading...) say no here
        protected virtual bool CanClose()
        {
            return true;
        }

        protected void AddFooter(FxButton b)
        {
            if (footer.Children.Count > 0) b.Margin = new Thickness(10, 0, 0, 0);
            footer.Children.Add(b);
        }

        void PlayOpen()
        {
            card.Opacity = 0;
            TranslateTransform mv = Anim.Move(card);
            mv.Y = 18;
            Anim.To(card, UIElement.OpacityProperty, 1, 260, Anim.Out, 0, true);
            Anim.To(mv, TranslateTransform.YProperty, 0, 360, Anim.Out, 0, true);
        }

        // closes with a short fade-out and returns the result of ShowDialog
        protected void Finish(bool? result)
        {
            if (closing) return;
            if (!CanClose()) return;
            closing = true;
            Anim.To(Anim.Move(card), TranslateTransform.YProperty, 10, 140);

            DoubleAnimation a = new DoubleAnimation();
            a.To = 0;
            a.Duration = new Duration(TimeSpan.FromMilliseconds(140));
            a.Completed += delegate
            {
                try { DialogResult = result; }
                catch { Close(); }
            };
            card.BeginAnimation(UIElement.OpacityProperty, a);
        }

        public void ShakeCard()
        {
            Anim.Shake(card);
        }

        void OnKeys(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Finish(false);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && defaultButton != null)
            {
                TextBox t = Keyboard.FocusedElement as TextBox;
                if (t != null && t.AcceptsReturn) return;
                defaultButton.PerformClick();
                e.Handled = true;
            }
        }

        public bool? ShowOn(Window owner)
        {
            if (owner != null && owner.IsVisible)
            {
                Owner = owner;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            return ShowDialog();
        }
    }

    // ======================================================================
    //  Message / confirm
    // ======================================================================
    class MessageWindow : FxWindow
    {
        public MessageWindow(string title, string text, string yesText, string noText, bool danger)
            : base(title, 540, 270, true)
        {
            TextBlock t = Ui.Txt(text, 14.5, T.Text, false);
            t.TextWrapping = TextWrapping.Wrap;
            t.VerticalAlignment = VerticalAlignment.Center;
            t.LineHeight = 22;
            bodyHost.Children.Add(t);

            if (noText != null)
            {
                FxButton no = new FxButton(noText, BtnKind.Secondary, null, 14);
                no.Click += delegate { Finish(false); };
                AddFooter(no);
            }
            FxButton yes = new FxButton(yesText, danger ? BtnKind.Danger : BtnKind.Primary, null, 14);
            yes.Click += delegate { Finish(true); };
            AddFooter(yes);
            defaultButton = yes;
        }
    }

    static class Msg
    {
        public static void Info(Window owner, string title, string text)
        {
            new MessageWindow(title, text, "OK", null, false).ShowOn(owner);
        }

        public static bool Confirm(Window owner, string title, string text, string yesText, bool danger)
        {
            return new MessageWindow(title, text, yesText, "Cancel", danger).ShowOn(owner) == true;
        }
    }

    // ======================================================================
    //  First start: normal user or administrator?
    // ======================================================================
    class ModeChoiceWindow : FxWindow
    {
        public const int Administrator = 1;
        public const int Normal = 2;
        public int Choice = 0;

        public ModeChoiceWindow() : base("Welcome", 780, 330, true)
        {
            ShowInTaskbar = true;

            StackPanel s = new StackPanel();
            s.VerticalAlignment = VerticalAlignment.Center;
            TextBlock h = Ui.Txt("Are You A Normal User Or An Internet Cafe's Administrator?", 25, T.Text, true);
            h.TextWrapping = TextWrapping.Wrap;
            TextBlock sub = Ui.Txt("Administrators protect admin mode with a password. Normal users get every feature with no password.", 14, T.Muted, false);
            sub.TextWrapping = TextWrapping.Wrap;
            sub.Margin = new Thickness(0, 12, 0, 0);
            s.Children.Add(h);
            s.Children.Add(sub);
            bodyHost.Children.Add(s);

            FxButton normal = new FxButton("Normal User", BtnKind.Secondary, Icons.User, 15);
            normal.SetPad(new Thickness(26, 15, 26, 15));
            normal.Click += delegate { Choice = Normal; Finish(true); };
            FxButton admin = new FxButton("Internet Cafe Administrator", BtnKind.Primary, Icons.Lock, 15);
            admin.SetPad(new Thickness(26, 15, 26, 15));
            admin.Click += delegate { Choice = Administrator; Finish(true); };
            AddFooter(normal);
            AddFooter(admin);
        }
    }

    // ======================================================================
    //  Set / change the admin password
    // ======================================================================
    class PasswordSetupWindow : FxWindow
    {
        FxTextBox txtOld, txtNew, txtConfirm;
        TextBlock err;

        public string NewPassword { get { return txtNew.Text; } }

        public PasswordSetupWindow(bool change)
            : base(change ? "Change Password" : "Set Admin Password", 480, change ? 560 : 480, true)
        {
            if (!change) ShowInTaskbar = true;

            StackPanel s = new StackPanel();
            TextBlock h = Ui.Txt(change ? "Change your password" : "Set a password", 24, T.Text, true);
            TextBlock sub = Ui.Txt(change ? "Enter your current password, then choose a new one."
                                          : "You will need it to turn on admin mode.", 13.5, T.Muted, false);
            sub.Margin = new Thickness(0, 6, 0, 22);
            s.Children.Add(h);
            s.Children.Add(sub);

            if (change)
            {
                txtOld = new FxTextBox("Current password", true, false, Icons.Lock);
                s.Children.Add(Ui.Field("Current password", txtOld));
            }
            txtNew = new FxTextBox("New password", true, false, Icons.Lock);
            txtConfirm = new FxTextBox("Type it again", true, false, Icons.Lock);
            s.Children.Add(Ui.Field("New password", txtNew));
            s.Children.Add(Ui.Field("Confirm new password", txtConfirm));

            err = Ui.Txt("", 13, T.Danger, false);
            s.Children.Add(err);
            bodyHost.Children.Add(s);

            FxButton cancel = new FxButton("Cancel", BtnKind.Secondary, null, 14);
            cancel.Click += delegate { Finish(false); };
            FxButton save = new FxButton("Save", BtnKind.Primary, Icons.Check, 14);
            save.Click += delegate
            {
                if (txtOld != null && !AccessConfig.Verify(txtOld.Text)) { Fail("Current password is wrong.", txtOld); return; }
                if (txtNew.Text.Length < 4) { Fail("Use at least 4 characters.", txtNew); return; }
                if (txtNew.Text != txtConfirm.Text) { Fail("The two passwords don't match.", txtConfirm); return; }
                Finish(true);
            };
            AddFooter(cancel);
            AddFooter(save);
            defaultButton = save;

            Loaded += delegate { (txtOld != null ? txtOld : txtNew).FocusInput(); };
        }

        void Fail(string message, FxTextBox box)
        {
            err.Text = message;
            box.Text = "";
            box.FocusInput();
            ShakeCard();
        }
    }

    // ======================================================================
    //  Admin hotkey while admin mode is on
    // ======================================================================
    class AdminMenuWindow : FxWindow
    {
        public const int None = 0;
        public const int TurnOff = 1;
        public const int ChangePw = 2;
        public int Choice = None;

        public AdminMenuWindow() : base("Admin Mode", 640, 250, true)
        {
            StackPanel s = new StackPanel();
            s.VerticalAlignment = VerticalAlignment.Center;
            s.Children.Add(Ui.Txt("Admin mode is on", 24, T.Text, true));
            TextBlock sub = Ui.Txt("Turn it off when you are done, or change the admin password.", 14, T.Muted, false);
            sub.Margin = new Thickness(0, 8, 0, 0);
            s.Children.Add(sub);
            bodyHost.Children.Add(s);

            FxButton close = new FxButton("Close", BtnKind.Secondary, null, 14);
            close.Click += delegate { Finish(false); };
            FxButton change = new FxButton("Change Password", BtnKind.Secondary, Icons.Lock, 14);
            change.Click += delegate { Choice = ChangePw; Finish(true); };
            FxButton off = new FxButton("Turn Off Admin Mode", BtnKind.Primary, null, 14);
            off.Click += delegate { Choice = TurnOff; Finish(true); };
            AddFooter(close);
            AddFooter(change);
            AddFooter(off);
            defaultButton = off;
        }
    }

    // ======================================================================
    //  Admin login
    // ======================================================================
    class PasswordWindow : FxWindow
    {
        FxTextBox txt;
        TextBlock err;

        public PasswordWindow() : base("Admin Login", 460, 360, true)
        {
            StackPanel s = new StackPanel();
            s.Children.Add(Ui.Txt("Enter password", 24, T.Text, true));
            TextBlock sub = Ui.Txt("Admin mode lets you manage Minecraft versions.", 13.5, T.Muted, false);
            sub.Margin = new Thickness(0, 6, 0, 22);
            s.Children.Add(sub);
            txt = new FxTextBox("Password", true, false, Icons.Lock);
            s.Children.Add(txt);
            err = Ui.Txt("", 13, T.Danger, false);
            err.Margin = new Thickness(2, 12, 0, 0);
            s.Children.Add(err);
            bodyHost.Children.Add(s);

            FxButton cancel = new FxButton("Cancel", BtnKind.Secondary, null, 14);
            cancel.Click += delegate { Finish(false); };
            FxButton ok = new FxButton("Unlock", BtnKind.Primary, Icons.Lock, 14);
            ok.Click += delegate
            {
                if (AccessConfig.Verify(txt.Text))
                {
                    Finish(true);
                }
                else
                {
                    err.Text = "Wrong password. Try again.";
                    txt.Text = "";
                    txt.FocusInput();
                    ShakeCard();
                }
            };
            AddFooter(cancel);
            AddFooter(ok);
            defaultButton = ok;
            Loaded += delegate { txt.FocusInput(); };
        }
    }

    // ======================================================================
    //  "Minecraft command line detected" popup
    // ======================================================================
    class DetectedWindow : FxWindow
    {
        public DetectedWindow() : base("Minecraft Detected", 560, 250, true)
        {
            Topmost = true;
            StackPanel s = new StackPanel();
            s.VerticalAlignment = VerticalAlignment.Center;
            s.Children.Add(Ui.Txt("Minecraft Command Line Detected", 24, T.Text, true));
            TextBlock sub = Ui.Txt("Do You Want To Add It To Versions?", 15, T.Muted, false);
            sub.Margin = new Thickness(0, 8, 0, 0);
            s.Children.Add(sub);
            bodyHost.Children.Add(s);

            FxButton no = new FxButton("No", BtnKind.Secondary, null, 14);
            no.Click += delegate { Finish(false); };
            FxButton yes = new FxButton("Yes", BtnKind.Primary, Icons.Check, 14);
            yes.Click += delegate { Finish(true); };
            AddFooter(no);
            AddFooter(yes);
            defaultButton = yes;
        }
    }

    // ======================================================================
    //  Add / edit a version by hand (name + launch command)
    // ======================================================================
    class EditorWindow : FxWindow
    {
        FxTextBox txtName, txtCmd;
        readonly string original;

        public string VersionName { get { return txtName.Text.Trim(); } }
        public string Command { get { return txtCmd.Text.TrimEnd(); } }

        public EditorWindow(string title, string okText, string name, string cmd, string originalName)
            : base(title, 680, 640, true)
        {
            original = originalName;

            StackPanel s = new StackPanel();
            txtName = new FxTextBox("Version name", false, false, null);
            txtName.Text = name;
            s.Children.Add(Ui.Field("Version name", txtName));

            txtCmd = new FxTextBox("Paste the launch command here", false, true, null);
            txtCmd.Height = 300;
            txtCmd.Text = cmd;
            s.Children.Add(Ui.Field("Launch command (saved into a .bat file)", txtCmd));
            bodyHost.Children.Add(s);

            FxButton cancel = new FxButton("Cancel", BtnKind.Secondary, null, 14);
            cancel.Click += delegate { Finish(false); };
            FxButton ok = new FxButton(okText, BtnKind.Primary, Icons.Check, 14);
            ok.Click += delegate { TryAccept(); };
            AddFooter(cancel);
            AddFooter(ok);
        }

        void TryAccept()
        {
            string n = VersionName;
            if (n.Length == 0) { Msg.Info(this, "Minecraft Launcher", "Please enter a version name."); return; }
            if (n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                Msg.Info(this, "Minecraft Launcher", "The name can't contain any of these characters:  \\ / : * ? \" < > |");
                return;
            }
            if (Command.Length == 0) { Msg.Info(this, "Minecraft Launcher", "Please enter the launch command."); return; }
            if (Store.Exists(n) && (original == null || !string.Equals(n, original, StringComparison.OrdinalIgnoreCase)))
            {
                Msg.Info(this, "Minecraft Launcher", "A version with that name already exists.");
                return;
            }
            Finish(true);
        }
    }

    // ======================================================================
    //  "Which Version?"
    // ======================================================================
    class PickVersionWindow : FxWindow
    {
        readonly FxCombo cmb;
        public string SelectedVersion { get { return cmb.SelectedItem; } }

        public PickVersionWindow(List<string> versions, string itemTitle, string preselect)
            : base("Which Version?", 520, 330, true)
        {
            StackPanel s = new StackPanel();
            s.Children.Add(Ui.Txt("Which Version?", 24, T.Text, true));
            TextBlock sub = Ui.Txt("Choose the Minecraft version to install \"" + itemTitle + "\" into.", 13.5, T.Muted, false);
            sub.TextWrapping = TextWrapping.Wrap;
            sub.Margin = new Thickness(0, 6, 0, 22);
            s.Children.Add(sub);

            cmb = new FxCombo();
            cmb.Searchable = versions.Count > 8;
            cmb.SetItems(versions);
            int i = preselect != null ? versions.IndexOf(preselect) : -1;
            cmb.SelectQuietly(i >= 0 ? i : 0);
            s.Children.Add(cmb);
            bodyHost.Children.Add(s);

            FxButton cancel = new FxButton("Cancel", BtnKind.Secondary, null, 14);
            cancel.Click += delegate { Finish(false); };
            FxButton ok = new FxButton("Continue", BtnKind.Primary, Icons.ChevronRight, 14);
            ok.Click += delegate { Finish(true); };
            AddFooter(cancel);
            AddFooter(ok);
            defaultButton = ok;
        }
    }

    // ======================================================================
    //  Download Minecraft from Mojang
    // ======================================================================
    class InstallVersionWindow : FxWindow
    {
        FxCombo cmbType, cmbMc, cmbLoader, cmbLoaderVer;
        FrameworkElement loaderVerField;
        int lvGen = 0;
        FxTextBox txtName;
        TextBlock lblStatus, err;
        FxProgress bar;
        FxButton btnGo, btnCancel, btnCustom;
        List<McVersionInfo> all = new List<McVersionInfo>();
        System.Threading.CancellationTokenSource cts;
        bool busy = false;
        bool nameTouched = false;
        bool settingName = false;

        public string CreatedName;
        public bool UseCustom;

        public InstallVersionWindow() : base("Download Minecraft", 720, 650, true)
        {
            StackPanel s = new StackPanel();
            s.Children.Add(Ui.Txt("Download Minecraft", 24, T.Text, true));
            TextBlock sub = Ui.Txt("Pick a version. The launcher downloads everything it needs from Mojang.", 13.5, T.Muted, false);
            sub.Margin = new Thickness(0, 6, 0, 22);
            s.Children.Add(sub);

            Grid row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cmbType = new FxCombo();
            cmbType.SetItems(new string[] { "Releases", "Snapshots", "Old versions" });
            cmbType.SelectQuietly(0);
            cmbMc = new FxCombo();
            cmbMc.Searchable = true;
            StackPanel f1 = Ui.Field("Type", cmbType);
            StackPanel f2 = Ui.Field("Minecraft version", cmbMc);
            Grid.SetColumn(f1, 0);
            Grid.SetColumn(f2, 2);
            row.Children.Add(f1);
            row.Children.Add(f2);
            s.Children.Add(row);

            cmbLoader = new FxCombo();
            cmbLoader.SetItems(new string[] { "Vanilla (no mods)", "Fabric (for mods)", "Forge (for mods)", "NeoForge (for mods)", "OptiFine (shaders & FPS)" });
            cmbLoader.SelectQuietly(0);
            s.Children.Add(Ui.Field("Mod loader", cmbLoader));

            cmbLoaderVer = new FxCombo();
            loaderVerField = Ui.Field("Loader version (newest first)", cmbLoaderVer);
            loaderVerField.Visibility = Visibility.Collapsed;
            s.Children.Add(loaderVerField);

            txtName = new FxTextBox("Name in the list", false, false, null);
            s.Children.Add(Ui.Field("Name in the list", txtName));

            lblStatus = Ui.Txt("", 13, T.Muted, false);
            lblStatus.TextTrimming = TextTrimming.CharacterEllipsis;
            lblStatus.Margin = new Thickness(2, 4, 0, 8);
            s.Children.Add(lblStatus);
            bar = new FxProgress();
            s.Children.Add(bar);
            err = Ui.Txt("", 13, T.Danger, false);
            err.TextWrapping = TextWrapping.Wrap;
            err.Margin = new Thickness(2, 12, 0, 0);
            s.Children.Add(err);
            bodyHost.Children.Add(s);

            btnCustom = new FxButton("Custom command...", BtnKind.Ghost, null, 14);
            btnCancel = new FxButton("Cancel", BtnKind.Secondary, null, 14);
            btnGo = new FxButton("Download", BtnKind.Primary, Icons.Download, 14);
            AddFooter(btnCustom);
            AddFooter(btnCancel);
            AddFooter(btnGo);
            defaultButton = btnGo;

            cmbType.SelectionChanged += delegate { FillVersions(); };
            cmbMc.SelectionChanged += delegate { UpdateName(); LoadLoaderVersionsAsync(); };
            cmbLoader.SelectionChanged += delegate { UpdateName(); LoadLoaderVersionsAsync(); };
            txtName.TextChanged += delegate { if (!settingName) nameTouched = true; };

            btnGo.Click += async delegate { await StartInstallAsync(); };
            btnCancel.Click += delegate
            {
                if (busy) { if (cts != null) cts.Cancel(); }
                else Finish(false);
            };
            btnCustom.Click += delegate
            {
                UseCustom = true;
                Finish(true);
            };

            Loaded += async delegate { await LoadVersionsAsync(); };
        }

        protected override bool CanClose()
        {
            if (busy)
            {
                if (cts != null) cts.Cancel();
                return false;
            }
            return true;
        }

        async Task LoadVersionsAsync()
        {
            lblStatus.Text = "Loading the version list from Mojang...";
            btnGo.IsEnabled = false;
            try
            {
                all = await McInstaller.GetVersionListAsync(System.Threading.CancellationToken.None);
                FillVersions();
                lblStatus.Text = "";
                btnGo.IsEnabled = true;
            }
            catch (Exception ex)
            {
                lblStatus.Text = "";
                err.Text = "Couldn't load the version list: " + ex.Message;
            }
        }

        void FillVersions()
        {
            int t = cmbType.SelectedIndex;
            List<string> ids = new List<string>();
            foreach (McVersionInfo v in all)
            {
                bool ok = (t == 0 && v.Type == "release") ||
                          (t == 1 && v.Type == "snapshot") ||
                          (t == 2 && (v.Type == "old_beta" || v.Type == "old_alpha"));
                if (ok) ids.Add(v.Id);
            }
            cmbMc.SetItems(ids);
            cmbMc.SelectedIndex = ids.Count > 0 ? 0 : -1;
            UpdateName();
        }

        void UpdateName()
        {
            if (nameTouched) return;
            settingName = true;
            string id = cmbMc.SelectedItem;
            txtName.Text = id == null ? "" : LoaderPrefix() + id;
            settingName = false;
        }

        void ReportProgress(string text, double fraction)
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                lblStatus.Text = text;
                bar.Value = fraction;
            }));
        }

        string LoaderKey(int index)
        {
            switch (index)
            {
                case 1: return "fabric";
                case 2: return "forge";
                case 3: return "neoforge";
                case 4: return "optifine";
                default: return "vanilla";
            }
        }

        string LoaderPrefix()
        {
            switch (cmbLoader.SelectedIndex)
            {
                case 1: return "Fabric ";
                case 2: return "Forge ";
                case 3: return "NeoForge ";
                case 4: return "OptiFine ";
                default: return "";
            }
        }

        // Forge / NeoForge / OptiFine: fill the "Loader version" list for the chosen Minecraft version
        async void LoadLoaderVersionsAsync()
        {
            int idx = cmbLoader.SelectedIndex;
            int gen = ++lvGen;
            if (idx < 2)
            {
                loaderVerField.Visibility = Visibility.Collapsed;
                return;
            }

            loaderVerField.Visibility = Visibility.Visible;
            cmbLoaderVer.SetItems(new string[0]);
            string mcId = cmbMc.SelectedItem;
            if (mcId == null) return;

            string loader = LoaderKey(idx);
            string title = McInstaller.LoaderTitle(loader);
            lblStatus.Text = "Looking for " + title + " builds...";
            err.Text = "";
            try
            {
                List<string> vs = await McInstaller.GetLoaderVersionsAsync(loader, mcId, System.Threading.CancellationToken.None);
                if (gen != lvGen) return;
                cmbLoaderVer.SetItems(vs);
                cmbLoaderVer.SelectQuietly(vs.Count > 0 ? 0 : -1);
                lblStatus.Text = "";
                if (vs.Count == 0) err.Text = title + " doesn't have a build for Minecraft " + mcId + ".";
            }
            catch (Exception ex)
            {
                if (gen != lvGen) return;
                lblStatus.Text = "";
                err.Text = "Couldn't load " + title + " builds: " + ex.Message;
            }
        }

        void SetBusy(bool b)
        {
            busy = b;
            cmbType.IsEnabled = !b;
            cmbMc.IsEnabled = !b;
            cmbLoader.IsEnabled = !b;
            cmbLoaderVer.IsEnabled = !b;
            txtName.IsEnabled = !b;
            btnGo.IsEnabled = !b;
            btnCustom.IsEnabled = !b;
        }

        async Task StartInstallAsync()
        {
            if (busy) return;
            err.Text = "";
            string id = cmbMc.SelectedItem;
            if (id == null) { err.Text = "Pick a Minecraft version first."; return; }

            string name = txtName.Text.Trim();
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                err.Text = "Type a valid name (it can't contain  \\ / : * ? \" < > | ).";
                return;
            }
            if (Store.Exists(name)) { err.Text = "A version with this name already exists."; return; }

            McVersionInfo mc = all.First(v => v.Id == id);
            string loader = LoaderKey(cmbLoader.SelectedIndex);
            string loaderVersion = cmbLoaderVer.SelectedItem;
            if (cmbLoader.SelectedIndex >= 2 && loaderVersion == null)
            {
                err.Text = "No " + McInstaller.LoaderTitle(loader) + " build is available for Minecraft " + id + ".";
                return;
            }

            SetBusy(true);
            bar.Value = 0;
            cts = new System.Threading.CancellationTokenSource();
            bool success = false;
            try
            {
                await McInstaller.InstallAsync(mc, loader, loaderVersion, name, ReportProgress, cts.Token);
                CreatedName = name;
                success = true;
            }
            catch (OperationCanceledException)
            {
                lblStatus.Text = "Cancelled. Press Download to continue where it stopped.";
            }
            catch (Exception ex)
            {
                lblStatus.Text = "";
                err.Text = "Download failed: " + ex.Message;
            }
            finally
            {
                busy = false;
                if (cts != null) { cts.Dispose(); cts = null; }
            }

            if (success)
            {
                Finish(true);
            }
            else
            {
                SetBusy(false);
            }
        }
    }

    // ======================================================================
    //  Install a mod / resource pack / modpack / shader into a version
    // ======================================================================
    class InstallModWindow : FxWindow
    {
        readonly string versionName;
        readonly ModSearchItem mod;
        FxCombo cmbVersion, cmbLoader;
        TextBlock lblVerCap, lblLoadCap;
        StackPanel depsList;
        FxToggle chkDeps;
        TextBlock lblStatus, lblDest;
        FxProgress progress;
        FxButton btnDownload;
        System.Windows.Shapes.Rectangle iconRect;
        Border iconBorder;
        TextBlock iconLetter;

        List<Dictionary<string, object>> rawVersions = new List<Dictionary<string, object>>();
        ModVersionMatch currentMatch = null;
        bool loadingOptions = true;
        bool busy = false;

        public InstallModWindow(ModSearchItem item, string version)
            : base("Install - " + item.Title, 740, 780, true)
        {
            mod = item;
            versionName = version;
            string targetFolder = VersionPaths.GetTargetFolder(versionName, item.ProjectType);

            StackPanel s = new StackPanel();

            // header
            Border head = Ui.Panel(16);
            head.Padding = new Thickness(18);
            head.Margin = new Thickness(0, 0, 0, 20);
            Grid hg = new Grid();
            hg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            hg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Grid iconHost = new Grid();
            iconHost.Width = 64;
            iconHost.Height = 64;
            iconBorder = new Border();
            iconBorder.CornerRadius = new CornerRadius(14);
            iconBorder.Background = T.AccentGrad();
            string letter = string.IsNullOrWhiteSpace(item.Title) ? "M" : item.Title.Trim().Substring(0, 1).ToUpperInvariant();
            iconLetter = Ui.Txt(letter, 28, new SolidColorBrush(Color.FromRgb(0x04, 0x16, 0x14)), true);
            iconLetter.HorizontalAlignment = HorizontalAlignment.Center;
            iconLetter.VerticalAlignment = VerticalAlignment.Center;
            iconBorder.Child = iconLetter;
            iconRect = new System.Windows.Shapes.Rectangle();
            iconRect.RadiusX = 14;
            iconRect.RadiusY = 14;
            iconRect.Visibility = Visibility.Collapsed;
            iconHost.Children.Add(iconBorder);
            iconHost.Children.Add(iconRect);
            hg.Children.Add(iconHost);

            StackPanel ht = new StackPanel();
            ht.VerticalAlignment = VerticalAlignment.Center;
            ht.Margin = new Thickness(16, 0, 0, 0);
            TextBlock tt = Ui.Txt(item.Title, 20, T.Text, true);
            tt.TextTrimming = TextTrimming.CharacterEllipsis;
            string meta = "by " + (string.IsNullOrWhiteSpace(item.Author) ? "Unknown" : item.Author) +
                "   \u2022   " + (item.ProjectType ?? "mod").ToUpperInvariant() + "   \u2022   " + version;
            TextBlock mt = Ui.Txt(meta, 12.5, T.Muted, false);
            mt.Margin = new Thickness(0, 4, 0, 0);
            ht.Children.Add(tt);
            ht.Children.Add(mt);
            Grid.SetColumn(ht, 1);
            hg.Children.Add(ht);
            head.Child = hg;
            s.Children.Add(head);

            if (!string.IsNullOrWhiteSpace(item.IconUrl)) LoadIconAsync(item.IconUrl);

            // version + loader
            Grid opts = new Grid();
            opts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            opts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            opts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cmbVersion = new FxCombo();
            cmbVersion.Searchable = true;
            cmbLoader = new FxCombo();
            lblVerCap = Ui.Cap("Minecraft version (releases only)");
            lblLoadCap = Ui.Cap("Mod loader / platform");
            StackPanel o1 = new StackPanel();
            o1.Children.Add(lblVerCap);
            o1.Children.Add(cmbVersion);
            StackPanel o2 = new StackPanel();
            o2.Children.Add(lblLoadCap);
            o2.Children.Add(cmbLoader);
            Grid.SetColumn(o2, 2);
            opts.Children.Add(o1);
            opts.Children.Add(o2);
            opts.Margin = new Thickness(0, 0, 0, 18);
            s.Children.Add(opts);

            // dependencies
            s.Children.Add(Ui.Cap("Dependencies"));
            Border depsCard = Ui.Panel(14);
            depsCard.Height = 130;
            depsCard.Padding = new Thickness(14, 10, 8, 10);
            depsList = new StackPanel();
            ScrollViewer dsv = new ScrollViewer();
            dsv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            dsv.Content = depsList;
            depsCard.Child = dsv;
            s.Children.Add(depsCard);

            Grid tg = new Grid();
            tg.Margin = new Thickness(0, 16, 0, 0);
            tg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            chkDeps = new FxToggle();
            chkDeps.IsOn = true;
            TextBlock ct = Ui.Txt("Automatically install required dependencies", 14, T.Text, false);
            ct.Margin = new Thickness(12, 0, 0, 0);
            ct.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(ct, 1);
            tg.Children.Add(chkDeps);
            tg.Children.Add(ct);
            s.Children.Add(tg);

            lblDest = Ui.Txt("Destination (" + versionName + "): " + targetFolder, 12, T.Muted, false);
            lblDest.TextTrimming = TextTrimming.CharacterEllipsis;
            lblDest.Margin = new Thickness(0, 16, 0, 8);
            s.Children.Add(lblDest);

            progress = new FxProgress();
            s.Children.Add(progress);
            lblStatus = Ui.Txt("Loading release versions from Modrinth...", 13, T.Muted, false);
            lblStatus.TextTrimming = TextTrimming.CharacterEllipsis;
            lblStatus.Margin = new Thickness(2, 10, 0, 0);
            s.Children.Add(lblStatus);
            bodyHost.Children.Add(s);

            FxButton btnClose = new FxButton("Close", BtnKind.Secondary, null, 14);
            btnClose.Click += delegate { Finish(false); };
            btnDownload = new FxButton("Install Now", BtnKind.Primary, Icons.Download, 14);
            btnDownload.IsEnabled = false;
            AddFooter(btnClose);
            AddFooter(btnDownload);
            defaultButton = btnDownload;

            cmbVersion.SelectionChanged += async delegate { if (!loadingOptions) await RefreshMatchAsync(); };
            cmbLoader.SelectionChanged += async delegate { if (!loadingOptions) await RefreshMatchAsync(); };
            btnDownload.Click += async delegate { await DownloadAsync(); };

            Loaded += async delegate { await InitDataAsync(); };
        }

        protected override bool CanClose()
        {
            return !busy;
        }

        async void LoadIconAsync(string url)
        {
            BitmapSource img = await Ui.LoadImageAsync(url);
            if (img == null) return;
            iconRect.Fill = new ImageBrush(img);
            iconRect.Visibility = Visibility.Visible;
            iconBorder.Visibility = Visibility.Collapsed;
            Anim.FadeIn(iconRect, 0, 0, 300);
        }

        async Task InitDataAsync()
        {
            try
            {
                rawVersions = await ModrinthApi.GetProjectVersionsRawAsync(mod.ProjectId);
                List<string> vers;
                List<string> loads;
                ModrinthApi.ExtractOptions(rawVersions, out vers, out loads);

                // detect Minecraft version + loader of the chosen launcher version
                List<string> cands;
                string detLoader;
                VersionDetector.Detect(versionName, out cands, out detLoader);
                string detVer = VersionDetector.PickBest(cands, vers);

                loadingOptions = true;
                List<string> verList = new List<string>(vers);
                if (detVer != null && IndexOfCI(verList, detVer) < 0) verList.Insert(0, detVer);
                cmbVersion.SetItems(verList);
                if (detVer != null)
                {
                    cmbVersion.SelectQuietly(IndexOfCI(verList, detVer));
                    lblVerCap.Text = "MINECRAFT VERSION (AUTO-DETECTED)";
                }
                else if (verList.Count > 0) cmbVersion.SelectQuietly(0);

                List<string> loadList = new List<string>(loads);
                bool loaderMatters = mod.ProjectType == "mod" || mod.ProjectType == "modpack";
                if (loaderMatters && detLoader != null && IndexOfCI(loadList, detLoader) < 0) loadList.Insert(0, detLoader);
                cmbLoader.SetItems(loadList);
                if (loaderMatters && detLoader != null)
                {
                    cmbLoader.SelectQuietly(IndexOfCI(loadList, detLoader));
                    lblLoadCap.Text = "MOD LOADER / PLATFORM (AUTO-DETECTED)";
                }
                else if (loadList.Count > 0) cmbLoader.SelectQuietly(0);
                loadingOptions = false;

                await RefreshMatchAsync();
            }
            catch (Exception ex)
            {
                lblStatus.Text = "Failed to load versions: " + ex.Message;
            }
        }

        static int IndexOfCI(List<string> list, string s)
        {
            for (int i = 0; i < list.Count; i++)
                if (string.Equals(list[i], s, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        void AddDepLine(string text, bool required)
        {
            TextBlock t = Ui.Txt(text, 13, required ? T.Text : T.Muted, false);
            t.Margin = new Thickness(0, 3, 0, 3);
            t.TextTrimming = TextTrimming.CharacterEllipsis;
            depsList.Children.Add(t);
        }

        async Task RefreshMatchAsync()
        {
            btnDownload.IsEnabled = false;
            currentMatch = null;
            depsList.Children.Clear();

            string ver = cmbVersion.SelectedItem;
            string loader = cmbLoader.SelectedItem;
            if (string.IsNullOrEmpty(ver) || string.IsNullOrEmpty(loader))
            {
                lblStatus.Text = "No release Minecraft version available for this item.";
                return;
            }

            lblStatus.Text = "Checking compatibility and dependencies...";
            ModVersionMatch match = ModrinthApi.FindMatch(rawVersions, ver, loader);
            if (match == null || string.IsNullOrEmpty(match.DownloadUrl))
            {
                lblStatus.Text = "No file found for " + ver + " (" + loader + ").";
                return;
            }

            await ModrinthApi.ResolveDependenciesAsync(match, ver, loader);
            currentMatch = match;

            if (match.Dependencies.Count == 0)
            {
                AddDepLine("No dependencies listed for this release.", false);
            }
            else
            {
                foreach (ModDepInfo dep in match.Dependencies)
                {
                    string dlFlag = !string.IsNullOrEmpty(dep.DownloadUrl) ? "   \u2713 ready" : "";
                    AddDepLine("[" + dep.DependencyType.ToUpperInvariant() + "]  " + dep.ResolvedName + dlFlag,
                        string.Equals(dep.DependencyType, "required", StringComparison.OrdinalIgnoreCase));
                }
            }

            lblStatus.Text = "Ready: " + match.FileName;
            btnDownload.IsEnabled = true;
        }

        async Task DownloadAsync()
        {
            if (currentMatch == null || busy) return;
            busy = true;
            btnDownload.IsEnabled = false;
            progress.Value = 0.15;
            lblStatus.Text = "Downloading " + currentMatch.FileName + "...";
            bool success = false;

            try
            {
                string destDir = VersionPaths.GetTargetFolder(versionName, mod.ProjectType);
                Directory.CreateDirectory(destDir);

                string mainDest = Path.Combine(destDir, currentMatch.FileName);
                await ModrinthApi.DownloadFileAsync(currentMatch.DownloadUrl, mainDest);
                InstalledNames.Record(destDir, currentMatch.FileName, mod.ProjectId, mod.Title);
                progress.Value = 0.65;

                if (mod.ProjectType == "modpack")
                {
                    // a modpack is a recipe: download its files and copy its settings into the game folder
                    lblStatus.Text = "Setting up the modpack...";
                    string gameDir = VersionPaths.GetGameDirOf(versionName);
                    await MrPack.InstallAsync(mainDest, gameDir, delegate (string text, double fraction)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            lblStatus.Text = text;
                            progress.Value = 0.65 + fraction * 0.34;
                        }));
                    });
                }
                else if (chkDeps.IsOn && currentMatch.Dependencies != null)
                {
                    foreach (ModDepInfo dep in currentMatch.Dependencies)
                    {
                        if (string.Equals(dep.DependencyType, "required", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrEmpty(dep.DownloadUrl) &&
                            !string.IsNullOrEmpty(dep.FileName))
                        {
                            lblStatus.Text = "Installing dependency: " + dep.ResolvedName + "...";
                            string depDest = Path.Combine(destDir, dep.FileName);
                            await ModrinthApi.DownloadFileAsync(dep.DownloadUrl, depDest);
                            InstalledNames.Record(destDir, dep.FileName, dep.ProjectId,
                                dep.ResolvedName == dep.ProjectId ? null : dep.ResolvedName);
                        }
                    }
                }

                progress.Value = 1.0;
                success = true;
            }
            catch (Exception ex)
            {
                progress.Value = 0;
                lblStatus.Text = "Download error: " + ex.Message;
            }
            finally
            {
                busy = false;
            }

            if (success) Finish(true);
            else btnDownload.IsEnabled = currentMatch != null;
        }
    }

    // ======================================================================
    //  Entry point
    // ======================================================================
    static class Program
    {
        [STAThread]
        static void Main()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            // every animation runs at 60 frames per second (much lighter on the GPU)
            Timeline.DesiredFrameRateProperty.OverrideMetadata(typeof(Timeline), new FrameworkPropertyMetadata(60));
            Application app = new Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            app.DispatcherUnhandledException += delegate (object s, DispatcherUnhandledExceptionEventArgs e)
            {
                e.Handled = true;
                System.Windows.MessageBox.Show("Something went wrong:\n" + e.Exception.Message,
                    "Finny Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            };

            AccessConfig.Load();
            if (!AccessConfig.Configured && !FirstRunSetup()) return;

            MainWindow w = new MainWindow();
            app.MainWindow = w;
            app.ShutdownMode = ShutdownMode.OnMainWindowClose;
            app.Run(w);
        }

        // Shown only the first time the app runs.
        static bool FirstRunSetup()
        {
            while (true)
            {
                ModeChoiceWindow f = new ModeChoiceWindow();
                if (f.ShowOn(null) != true) return false;   // window closed: ask again next start

                if (f.Choice == ModeChoiceWindow.Normal)
                {
                    if (AccessConfig.SetNormalUser()) return true;
                    continue;
                }

                PasswordSetupWindow s = new PasswordSetupWindow(false);
                if (s.ShowOn(null) != true) continue;           // back to the question
                if (AccessConfig.SetAdmin(s.NewPassword))
                {
                    AccessConfig.StartInAdmin = true;           // starts with admin mode on
                    return true;
                }
            }
        }
    }

    class VersionItemRef
    {
        public Border Root;
        public SolidColorBrush Bg;
        public Border Bar;
        public bool Selected;
    }

    class LibCache
    {
        public ModSearchPage Page;
        public List<Border> Cards = new List<Border>();
        public bool Ready;
    }

    class LibCardRef
    {
        public ModSearchItem Item;
        public FxButton Button;
        public FrameworkElement Done;
    }

    // ======================================================================
    //  Main window
    // ======================================================================
    class MainWindow : Window
    {
        const double SideFull = 300;
        const double SideMini = 72;
        static readonly Color RestC = T.CardC;
        static readonly Color HoverC = T.CardHiC;
        static readonly Color SelC = Color.FromRgb(0x15, 0x3A, 0x3B);

        // shell
        Border shell;
        Grid playPage;
        Grid libPage;
        FxButton[] navBtns = new FxButton[5];
        string[] navTypes = new string[] { null, "mod", "resourcepack", "modpack", "shader" };
        string[] navHeadings = new string[] { "Play", "Mods", "Resource Packs", "Modpacks", "Shaders" };
        Grid navHost;
        Border navIndicator;
        TranslateTransform navTx = new TranslateTransform(0, 0);
        int currentTab = -1;
        FrameworkElement badge;
        string activeProjectType = "mod";

        // play page
        StackPanel versionList;
        TextBlock lblVersionCount;
        Dictionary<string, VersionItemRef> versionItems = new Dictionary<string, VersionItemRef>();
        string selectedVersion;
        FxButton btnAdd, btnPlay, btnEdit, btnDelete;
        TextBlock lblName, lblHint, lblUuid;
        FxTextBox txtUsername;

        // library page
        Border sidebar;
        Grid sideBody;
        TextBlock lblSidebarTitle;
        FxCombo cmbLibVersion;
        StackPanel sideList;
        FxButton btnSidebarToggle;
        bool sidebarCollapsed = false;
        bool loadingLibVersions = false;
        HashSet<string> installedKeys = new HashSet<string>();   // "version|projectId" installed this session
        int sideGen = 0;
        Dictionary<string, LibCache> libCache = new Dictionary<string, LibCache>();   // first page of each tab, built before it is opened
        TextBlock lblLibHeader, lblLibInfo;
        FxTextBox txtSearch;
        ScrollViewer libScroll;
        StackPanel libStack;
        DispatcherTimer searchTimer;
        int searchGeneration = 0;
        int libOffset = 0;
        int libTotal = 0;
        bool libHasMore = false;
        bool libLoadingMore = false;
        string libType = "mod";
        string libQuery = "";
        UIElement libFooter;
        DateTime libRetryAt = DateTime.MinValue;

        // state
        bool admin = AccessConfig.NormalUser || AccessConfig.StartInAdmin;
        bool isLaunching = false;
        bool rDown = false;
        bool fourDown = false;

        // detection of Minecraft started by another launcher
        DispatcherTimer detectTimer;
        HashSet<int> seenMcPids = new HashSet<int>();
        bool detectBusy = false;

        public MainWindow()
        {
            LauncherSettings.Load();
            Title = "Finny Launcher";
            Icon = DirtIcon.Load();
            WindowStyle = WindowStyle.None;
            AllowsTransparency = false;
            Background = new SolidColorBrush(T.BgC);
            ResizeMode = ResizeMode.CanMinimize;
            FontFamily = T.Font;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            Rect wa = SystemParameters.WorkArea;
            Width = Math.Min(1260, wa.Width - 16);
            Height = Math.Min(800, wa.Height - 16);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            shell = new Border();
            shell.BorderThickness = new Thickness(1);
            shell.BorderBrush = T.Line;
            LinearGradientBrush bg = new LinearGradientBrush();
            bg.StartPoint = new Point(0, 0);
            bg.EndPoint = new Point(1, 1);
            bg.GradientStops.Add(new GradientStop(Color.FromRgb(0x0D, 0x12, 0x1C), 0));
            bg.GradientStops.Add(new GradientStop(Color.FromRgb(0x08, 0x0B, 0x11), 1));
            shell.Background = bg;

            Grid root = new Grid();
            root.Children.Add(BuildGlow());

            Grid layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(70) });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid bar = BuildTitleBar();
            Grid.SetRow(bar, 0);
            layout.Children.Add(bar);

            Grid pages = new Grid();
            Grid.SetRow(pages, 1);
            playPage = BuildPlayPage();
            libPage = BuildLibPage();
            libPage.Visibility = Visibility.Collapsed;
            pages.Children.Add(playPage);
            pages.Children.Add(libPage);
            layout.Children.Add(pages);

            root.Children.Add(layout);
            shell.Child = root;
            Content = shell;

            Deactivated += delegate { rDown = false; fourDown = false; };

            Loaded += delegate
            {
                ShowTab(0, true);
                Anim.FadeIn(shell, 0, 0, 380);
                StartMinecraftDetection();
                PrefetchLibrariesAsync();
            };

            LoadList(null);
        }

        // ---------------------------------------------------------------- background glow
        FrameworkElement BuildGlow()
        {
            Grid g = new Grid();
            g.IsHitTestVisible = false;
            g.Children.Add(MakeBlob(T.AccentC, 640, HorizontalAlignment.Left, VerticalAlignment.Top,
                new Thickness(-220, -260, 0, 0), 60, 40, 17));
            g.Children.Add(MakeBlob(T.Accent2C, 720, HorizontalAlignment.Right, VerticalAlignment.Bottom,
                new Thickness(0, 0, -260, -300), -70, -50, 21));
            return g;
        }

        System.Windows.Shapes.Ellipse MakeBlob(Color c, double size, HorizontalAlignment ha, VerticalAlignment va,
            Thickness margin, double dx, double dy, double seconds)
        {
            System.Windows.Shapes.Ellipse e = new System.Windows.Shapes.Ellipse();
            e.Width = size;
            e.Height = size;
            e.HorizontalAlignment = ha;
            e.VerticalAlignment = va;
            e.Margin = margin;
            RadialGradientBrush rb = new RadialGradientBrush();
            rb.GradientStops.Add(new GradientStop(Color.FromArgb(0x34, c.R, c.G, c.B), 0));
            rb.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1));
            e.Fill = rb;
            return e;
        }

        // ---------------------------------------------------------------- title bar
        Grid BuildTitleBar()
        {
            Grid bar = new Grid();
            bar.Background = Brushes.Transparent;
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            bar.MouseLeftButtonDown += delegate (object s, MouseButtonEventArgs e)
            {
                if (e.ButtonState == MouseButtonState.Pressed)
                {
                    try { DragMove(); } catch { }
                }
            };

            // logo
            StackPanel logo = new StackPanel();
            logo.Orientation = Orientation.Horizontal;
            logo.VerticalAlignment = VerticalAlignment.Center;
            logo.Margin = new Thickness(26, 0, 30, 0);
            Image img = new Image();
            img.Source = DirtIcon.Create(64);
            img.Width = 32;
            img.Height = 32;
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
            TextBlock name = Ui.Txt("Finny Launcher", 19, T.Text, true);
            name.Margin = new Thickness(12, 0, 0, 0);
            name.VerticalAlignment = VerticalAlignment.Center;
            logo.Children.Add(img);
            logo.Children.Add(name);
            Grid.SetColumn(logo, 0);
            bar.Children.Add(logo);

            // tabs with a sliding highlight
            navHost = new Grid();
            navHost.VerticalAlignment = VerticalAlignment.Center;
            navIndicator = new Border();
            navIndicator.CornerRadius = new CornerRadius(12);
            navIndicator.HorizontalAlignment = HorizontalAlignment.Left;
            navIndicator.VerticalAlignment = VerticalAlignment.Stretch;
            navIndicator.Background = T.Br(Color.FromArgb(0x30, 0x34, 0xD3, 0x99));
            navIndicator.BorderBrush = T.Br(Color.FromArgb(0x70, 0x34, 0xD3, 0x99));
            navIndicator.BorderThickness = new Thickness(1);
            navIndicator.Width = 80;
            navIndicator.RenderTransform = navTx;
            navHost.Children.Add(navIndicator);

            StackPanel tabs = new StackPanel();
            tabs.Orientation = Orientation.Horizontal;
            for (int i = 0; i < navBtns.Length; i++)
            {
                FxButton b = new FxButton(navHeadings[i], BtnKind.Ghost, null, 14);
                b.SetPad(new Thickness(18, 9, 18, 9));
                int idx = i;
                b.Click += delegate { ShowTab(idx, false); };
                navBtns[i] = b;
                tabs.Children.Add(b);
            }
            navHost.Children.Add(tabs);
            Grid.SetColumn(navHost, 1);
            bar.Children.Add(navHost);

            // admin badge
            Border pill = new Border();
            pill.CornerRadius = new CornerRadius(14);
            pill.Padding = new Thickness(12, 6, 14, 6);
            pill.Background = T.Br(Color.FromArgb(0x30, 0xFB, 0xBF, 0x24));
            pill.BorderBrush = T.Br(Color.FromArgb(0x80, 0xFB, 0xBF, 0x24));
            pill.BorderThickness = new Thickness(1);
            pill.VerticalAlignment = VerticalAlignment.Center;
            pill.Margin = new Thickness(0, 0, 14, 0);
            pill.Visibility = Visibility.Collapsed;
            StackPanel ps = new StackPanel();
            ps.Orientation = Orientation.Horizontal;
            System.Windows.Shapes.Ellipse dot = new System.Windows.Shapes.Ellipse();
            dot.Width = 8;
            dot.Height = 8;
            dot.Fill = T.Warn;
            dot.VerticalAlignment = VerticalAlignment.Center;
            TextBlock pt = Ui.Txt("ADMIN MODE", 12, T.Warn, true);
            pt.Margin = new Thickness(8, 0, 0, 0);
            ps.Children.Add(dot);
            ps.Children.Add(pt);
            pill.Child = ps;
            Anim.Xf(pill);
            Grid.SetColumn(pill, 3);
            bar.Children.Add(pill);
            badge = pill;

            // window buttons
            StackPanel wb = new StackPanel();
            wb.Orientation = Orientation.Horizontal;
            wb.VerticalAlignment = VerticalAlignment.Center;
            wb.Margin = new Thickness(0, 0, 16, 0);
            FxButton min = new FxButton("", BtnKind.Ghost, Icons.Minimize, 14);
            min.SetPad(new Thickness(10, 9, 10, 9));
            min.Click += delegate { WindowState = WindowState.Minimized; };
            FxButton close = new FxButton("", BtnKind.Ghost, Icons.Close, 14);
            close.SetPad(new Thickness(10, 9, 10, 9));
            close.Margin = new Thickness(4, 0, 0, 0);
            close.Click += delegate { Close(); };
            wb.Children.Add(min);
            wb.Children.Add(close);
            Grid.SetColumn(wb, 4);
            bar.Children.Add(wb);

            return bar;
        }

        void MoveIndicator(int idx, bool animate)
        {
            FxButton b = navBtns[idx];
            navHost.UpdateLayout();
            Point p = b.TranslatePoint(new Point(0, 0), navHost);
            double w = b.ActualWidth;
            if (!animate)
            {
                navTx.BeginAnimation(TranslateTransform.XProperty, null);
                navTx.X = p.X;
                navIndicator.BeginAnimation(FrameworkElement.WidthProperty, null);
                navIndicator.Width = w;
            }
            else
            {
                Anim.To(navTx, TranslateTransform.XProperty, p.X, 420, Anim.Out, 0, false);
                Anim.To(navIndicator, FrameworkElement.WidthProperty, w, 420, Anim.Out, 0, false);
            }
        }

        void ShowTab(int idx, bool first)
        {
            if (idx == currentTab) return;
            currentTab = idx;
            for (int i = 0; i < navBtns.Length; i++)
                navBtns[i].SetRestTextColor(i == idx ? T.TextC : T.MutedC);
            MoveIndicator(idx, !first);

            if (idx == 0)
            {
                libPage.Visibility = Visibility.Collapsed;
                playPage.Visibility = Visibility.Visible;
                Anim.FadeIn(playPage, 0, 18, 360);
            }
            else
            {
                activeProjectType = navTypes[idx];
                playPage.Visibility = Visibility.Collapsed;
                libPage.Visibility = Visibility.Visible;
                Anim.FadeIn(libPage, 0, 18, 360);
                OnLibraryOpened();
            }
        }

        // ================================================================= PLAY PAGE
        Grid BuildPlayPage()
        {
            Grid g = new Grid();
            g.Margin = new Thickness(26, 0, 26, 26);
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // ---- left: versions
            Border left = Ui.Panel(20);
            Grid lg = new Grid();
            lg.RowDefinitions.Add(new RowDefinition { Height = new GridLength(66) });
            lg.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Grid head = new Grid();
            head.Margin = new Thickness(22, 0, 16, 0);
            StackPanel ht = new StackPanel();
            ht.VerticalAlignment = VerticalAlignment.Center;
            ht.Children.Add(Ui.Txt("VERSIONS", 12, T.Muted, true));
            lblVersionCount = Ui.Txt("", 12, T.Muted, false);
            lblVersionCount.Margin = new Thickness(0, 2, 0, 0);
            ht.Children.Add(lblVersionCount);
            head.Children.Add(ht);
            btnAdd = new FxButton("", BtnKind.Primary, Icons.Plus, 14);
            btnAdd.SetPad(new Thickness(11, 10, 11, 10));
            btnAdd.HorizontalAlignment = HorizontalAlignment.Right;
            btnAdd.VerticalAlignment = VerticalAlignment.Center;
            btnAdd.Click += delegate { AddVersion(); };
            head.Children.Add(btnAdd);
            Grid.SetRow(head, 0);

            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            sv.Margin = new Thickness(14, 0, 8, 14);
            versionList = new StackPanel();
            sv.Content = versionList;
            Grid.SetRow(sv, 1);

            lg.Children.Add(head);
            lg.Children.Add(sv);
            left.Child = lg;
            Grid.SetColumn(left, 0);
            g.Children.Add(left);

            // ---- right
            ScrollViewer rsv = new ScrollViewer();
            rsv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            rsv.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Grid.SetColumn(rsv, 2);
            StackPanel right = new StackPanel();
            right.Margin = new Thickness(0, 0, 6, 0);
            rsv.Content = right;

            // hero
            Border hero = Ui.Panel(22);
            hero.Padding = new Thickness(34, 28, 34, 30);
            LinearGradientBrush hb = new LinearGradientBrush();
            hb.StartPoint = new Point(0, 0);
            hb.EndPoint = new Point(1, 1);
            hb.GradientStops.Add(new GradientStop(Color.FromArgb(0xF0, 0x1B, 0x2A, 0x3A), 0));
            hb.GradientStops.Add(new GradientStop(Color.FromArgb(0xF0, 0x12, 0x17, 0x23), 1));
            hero.Background = hb;
            StackPanel hs = new StackPanel();
            hs.Children.Add(Ui.Txt("SELECTED VERSION", 12, T.Muted, true));
            lblName = Ui.Txt("No version selected", 38, T.Text, true);
            lblName.Margin = new Thickness(0, 6, 0, 0);
            lblName.TextTrimming = TextTrimming.CharacterEllipsis;
            hs.Children.Add(lblName);
            lblHint = Ui.Txt("", 15, T.Muted, false);
            lblHint.Margin = new Thickness(0, 6, 0, 0);
            lblHint.TextWrapping = TextWrapping.Wrap;
            hs.Children.Add(lblHint);

            StackPanel actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.Margin = new Thickness(0, 26, 0, 0);
            btnPlay = new FxButton("PLAY", BtnKind.Primary, Icons.Play, 19);
            btnPlay.SetPad(new Thickness(46, 15, 46, 15));
            btnPlay.IsEnabled = false;
            btnPlay.Click += async delegate { await PlaySelectedAsync(); };
            btnEdit = new FxButton("Edit", BtnKind.Secondary, Icons.Edit, 15);
            btnEdit.SetPad(new Thickness(22, 15, 22, 15));
            btnEdit.Margin = new Thickness(14, 0, 0, 0);
            btnEdit.Click += delegate { EditSelected(); };
            btnDelete = new FxButton("Delete", BtnKind.Danger, Icons.Trash, 15);
            btnDelete.SetPad(new Thickness(22, 15, 22, 15));
            btnDelete.Margin = new Thickness(14, 0, 0, 0);
            btnDelete.Click += delegate { DeleteSelected(); };
            actions.Children.Add(btnPlay);
            actions.Children.Add(btnEdit);
            actions.Children.Add(btnDelete);
            hs.Children.Add(actions);
            hero.Child = hs;
            right.Children.Add(hero);

            // player card
            Border player = Ui.Panel(22);
            player.Padding = new Thickness(30, 24, 30, 24);
            player.Margin = new Thickness(0, 18, 0, 0);
            StackPanel ps = new StackPanel();
            ps.Children.Add(Ui.Cap("Offline player username"));
            txtUsername = new FxTextBox("Enter offline username...", false, false, Icons.User);
            txtUsername.Text = LauncherSettings.OfflineUsername;
            ps.Children.Add(txtUsername);
            lblUuid = Ui.Txt("Offline UUID: " + OfflineAccount.GetOfflineUuid(txtUsername.Text), 12, T.Muted, false);
            lblUuid.Margin = new Thickness(2, 10, 0, 0);
            lblUuid.TextTrimming = TextTrimming.CharacterEllipsis;
            ps.Children.Add(lblUuid);
            player.Child = ps;
            right.Children.Add(player);

            txtUsername.TextChanged += delegate
            {
                string clean = CleanUser();
                lblUuid.Text = "Offline UUID: " + OfflineAccount.GetOfflineUuid(clean);
                LauncherSettings.SaveUsername(clean);
                if (selectedVersion != null && !isLaunching) lblHint.Text = "Ready to launch as " + clean + ".";
            };

            g.Children.Add(rsv);
            return g;
        }

        string CleanUser()
        {
            string t = txtUsername.Text;
            return string.IsNullOrWhiteSpace(t) ? "Player" : t.Trim();
        }

        VersionItemRef BuildVersionItem(string name)
        {
            VersionItemRef r = new VersionItemRef();
            Border b = new Border();
            b.Height = 54;
            b.CornerRadius = new CornerRadius(14);
            b.Margin = new Thickness(0, 0, 0, 8);
            b.Cursor = Cursors.Hand;
            b.BorderThickness = new Thickness(1);
            b.BorderBrush = T.Br(Color.FromArgb(0x30, 0x6B, 0x7A, 0xA3));
            r.Bg = T.Br(RestC);
            b.Background = r.Bg;
            r.Root = b;
            Anim.Xf(b);

            Grid g = new Grid();
            r.Bar = new Border();
            r.Bar.Width = 4;
            r.Bar.CornerRadius = new CornerRadius(2);
            r.Bar.Background = T.AccentGrad();
            r.Bar.HorizontalAlignment = HorizontalAlignment.Left;
            r.Bar.Margin = new Thickness(0, 13, 0, 13);
            r.Bar.Opacity = 0;
            TextBlock t = Ui.Txt(name, 15, T.Text, true);
            t.Margin = new Thickness(22, 0, 14, 0);
            t.VerticalAlignment = VerticalAlignment.Center;
            t.TextTrimming = TextTrimming.CharacterEllipsis;
            g.Children.Add(r.Bar);
            g.Children.Add(t);
            b.Child = g;

            b.MouseEnter += delegate
            {
                if (!r.Selected) Anim.ColorTo(r.Bg, HoverC, 150);
                Anim.To(Anim.Move(b), TranslateTransform.XProperty, 4, 170);
            };
            b.MouseLeave += delegate
            {
                Anim.ColorTo(r.Bg, r.Selected ? SelC : RestC, 220);
                Anim.To(Anim.Move(b), TranslateTransform.XProperty, 0, 220);
            };
            b.MouseLeftButtonDown += delegate { SelectVersion(name); };
            return r;
        }

        void LoadList(string select)
        {
            versionList.Children.Clear();
            versionItems.Clear();
            List<string> names = new List<string>();
            try { names = Store.Names(); }
            catch (Exception ex)
            {
                Msg.Info(this, "Minecraft Launcher", "Couldn't read the versions folder:\n" + ex.Message);
            }

            int i = 0;
            foreach (string n in names)
            {
                VersionItemRef r = BuildVersionItem(n);
                versionItems[n] = r;
                versionList.Children.Add(r.Root);
                Anim.FadeIn(r.Root, Math.Min(i, 10) * 45, 12, 340);
                i++;
            }
            lblVersionCount.Text = names.Count == 1 ? "1 version" : names.Count + " versions";

            string keep = select;
            if (keep == null && selectedVersion != null && versionItems.ContainsKey(selectedVersion)) keep = selectedVersion;
            if (keep != null && versionItems.ContainsKey(keep)) SelectVersion(keep);
            else SelectVersion(null);
        }

        void SelectVersion(string name)
        {
            selectedVersion = name;
            foreach (KeyValuePair<string, VersionItemRef> kv in versionItems)
            {
                bool sel = kv.Key == name;
                VersionItemRef r = kv.Value;
                r.Selected = sel;
                Anim.ColorTo(r.Bg, sel ? SelC : RestC, 220);
                Anim.To(r.Bar, UIElement.OpacityProperty, sel ? 1.0 : 0.0, 220);
            }
            RefreshPlayState();
        }

        void SetShown(UIElement e, bool show)
        {
            e.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        void RefreshPlayState()
        {
            string n = selectedVersion;
            bool has = n != null;
            string username = CleanUser();

            badge.Visibility = (admin && !AccessConfig.NormalUser) ? Visibility.Visible : Visibility.Collapsed;
            SetShown(btnAdd, admin && !isLaunching);
            SetShown(btnEdit, admin);
            SetShown(btnDelete, admin);
            btnEdit.IsEnabled = has && !isLaunching;
            btnDelete.IsEnabled = has && !isLaunching;
            btnPlay.IsEnabled = has && !isLaunching;

            lblName.Text = has ? n : "No version selected";

            if (isLaunching)
                lblHint.Text = "Minecraft is running as " + username + ". This window will come back when it closes.";
            else if (has)
                lblHint.Text = "Ready to launch as " + username + ".";
            else if (versionItems.Count == 0)
                lblHint.Text = admin ? "No versions yet. Press + to download one."
                                     : "No versions available yet. Ask an admin to add one.";
            else
                lblHint.Text = "Pick a version from the list on the left.";

        }

        // ---------------------------------------------------------------- play / add / edit / delete
        async Task PlaySelectedAsync()
        {
            string n = selectedVersion;
            if (n == null || isLaunching) return;

            string username = CleanUser();
            LauncherSettings.SaveUsername(username);

            try
            {
                string originalCmd = Store.ReadCommand(n);
                Store.Write(n, OfflineAccount.ApplyPlayerToCommand(originalCmd, username));
            }
            catch (Exception ex)
            {
                Msg.Info(this, "Minecraft Launcher", "Couldn't update player username and UUID in the .bat file:\n" + ex.Message);
                return;
            }

            isLaunching = true;
            RefreshPlayState();
            lblHint.Text = "Launching " + n + " as " + username + "...";

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "cmd.exe";
                psi.Arguments = "/c \"" + Store.PathOf(n) + "\"";
                psi.WorkingDirectory = Store.BaseDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;

                Hide();

                await Task.Run(delegate
                {
                    using (Process proc = Process.Start(psi))
                    {
                        if (proc != null) proc.WaitForExit();
                    }
                });
            }
            catch (Exception ex)
            {
                Show();
                Msg.Info(this, "Minecraft Launcher", "Couldn't launch this version:\n" + ex.Message);
            }
            finally
            {
                isLaunching = false;
                Show();
                WindowState = WindowState.Normal;
                Activate();
                RefreshPlayState();
                lblHint.Text = "Minecraft closed. Ready to launch as " + username + ".";
            }
        }

        void AddVersion()
        {
            if (!admin) return;

            // main way: pick a version and let the launcher download it from Mojang
            InstallVersionWindow dl = new InstallVersionWindow();
            if (dl.ShowOn(this) != true) return;
            if (!dl.UseCustom)
            {
                LoadList(dl.CreatedName);
                return;
            }

            // "Custom command..." : paste a launch command by hand
            EditorWindow f = new EditorWindow("Add Minecraft Version", "Add", "", "", null);
            if (f.ShowOn(this) != true) return;
            try
            {
                Store.Write(f.VersionName, f.Command);
                LoadList(f.VersionName);
            }
            catch (Exception ex)
            {
                Msg.Info(this, "Minecraft Launcher", "Couldn't save the version:\n" + ex.Message);
            }
        }

        void EditSelected()
        {
            if (!admin) return;
            string old = selectedVersion;
            if (old == null) return;

            string cmd = "";
            try { cmd = Store.ReadCommand(old); } catch { }

            EditorWindow f = new EditorWindow("Edit Minecraft Version", "Save", old, cmd, old);
            if (f.ShowOn(this) != true) return;
            try
            {
                string nn = f.VersionName;
                if (!string.Equals(nn, old, StringComparison.Ordinal))
                    File.Move(Store.PathOf(old), Store.PathOf(nn));
                Store.Write(nn, f.Command);
                LoadList(nn);
            }
            catch (Exception ex)
            {
                Msg.Info(this, "Minecraft Launcher", "Couldn't save the changes:\n" + ex.Message);
                LoadList(old);
            }
        }

        void DeleteSelected()
        {
            if (!admin) return;
            string n = selectedVersion;
            if (n == null) return;
            if (!Msg.Confirm(this, "Delete version", "Delete \"" + n + "\"?\nThis also deletes its .bat file.", "Delete", true)) return;
            try
            {
                File.Delete(Store.PathOf(n));
            }
            catch (Exception ex)
            {
                Msg.Info(this, "Minecraft Launcher", "Couldn't delete:\n" + ex.Message);
            }
            selectedVersion = null;
            LoadList(null);
        }

        // ================================================================= LIBRARY PAGE
        Grid BuildLibPage()
        {
            Grid g = new Grid();
            g.Margin = new Thickness(26, 0, 26, 26);
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // ---- left bar: installed items
            sidebar = Ui.Panel(20);
            sidebar.Width = SideFull;
            sidebar.ClipToBounds = true;
            Grid sg = new Grid();
            sg.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            sg.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            sideBody = new Grid();
            sideBody.RowDefinitions.Add(new RowDefinition { Height = new GridLength(56) });
            sideBody.RowDefinitions.Add(new RowDefinition { Height = new GridLength(58) });
            sideBody.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            lblSidebarTitle = Ui.Txt("Installed Mods", 16, T.Text, true);
            lblSidebarTitle.Margin = new Thickness(22, 0, 0, 0);
            lblSidebarTitle.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(lblSidebarTitle, 0);

            cmbLibVersion = new FxCombo();
            cmbLibVersion.Margin = new Thickness(16, 0, 16, 10);
            cmbLibVersion.VerticalAlignment = VerticalAlignment.Top;
            cmbLibVersion.SelectionChanged += delegate
            {
                if (loadingLibVersions) return;
                RefreshSidebar();
                ApplyCardStates();
            };
            Grid.SetRow(cmbLibVersion, 1);

            ScrollViewer ssv = new ScrollViewer();
            ssv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            ssv.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            ssv.Margin = new Thickness(10, 0, 6, 6);
            sideList = new StackPanel();
            ssv.Content = sideList;
            Grid.SetRow(ssv, 2);

            sideBody.Children.Add(lblSidebarTitle);
            sideBody.Children.Add(cmbLibVersion);
            sideBody.Children.Add(ssv);
            Grid.SetRow(sideBody, 0);

            btnSidebarToggle = new FxButton("Minimize", BtnKind.Ghost, Icons.ChevronLeft, 14);
            btnSidebarToggle.Margin = new Thickness(10, 4, 10, 12);
            btnSidebarToggle.Click += delegate { ToggleSidebar(); };
            Grid.SetRow(btnSidebarToggle, 1);

            sg.Children.Add(sideBody);
            sg.Children.Add(btnSidebarToggle);
            sidebar.Child = sg;
            Grid.SetColumn(sidebar, 0);
            g.Children.Add(sidebar);

            // ---- right: store
            Grid content = new Grid();
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(content, 2);

            StackPanel hd = new StackPanel();
            lblLibHeader = Ui.Txt("Mods", 30, T.Text, true);
            lblLibInfo = Ui.Txt("", 12.5, T.Muted, false);
            lblLibInfo.TextTrimming = TextTrimming.CharacterEllipsis;
            lblLibInfo.Margin = new Thickness(2, 4, 0, 0);
            hd.Children.Add(lblLibHeader);
            hd.Children.Add(lblLibInfo);
            Grid.SetRow(hd, 0);

            txtSearch = new FxTextBox("Search Modrinth...", false, false, Icons.Search);
            txtSearch.Margin = new Thickness(0, 16, 0, 16);
            Grid.SetRow(txtSearch, 1);

            searchTimer = new DispatcherTimer();
            searchTimer.Interval = TimeSpan.FromMilliseconds(380);
            searchTimer.Tick += async delegate
            {
                searchTimer.Stop();
                await RunLibrarySearchAsync(activeProjectType, txtSearch.Text);
            };
            txtSearch.TextChanged += delegate
            {
                searchTimer.Stop();
                searchTimer.Start();
            };

            libScroll = new ScrollViewer();
            libScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            libScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            libStack = new StackPanel();
            libStack.Margin = new Thickness(0, 0, 8, 0);
            libScroll.Content = libStack;
            libScroll.ScrollChanged += delegate { CheckLibraryScroll(); };
            Grid.SetRow(libScroll, 2);

            content.Children.Add(hd);
            content.Children.Add(txtSearch);
            content.Children.Add(libScroll);
            g.Children.Add(content);
            return g;
        }

        async void OnLibraryOpened()
        {
            lblLibHeader.Text = navHeadings[currentTab];
            lblSidebarTitle.Text = "Installed " + navHeadings[currentTab];
            PopulateLibVersions();
            RefreshSidebar();
            await RunLibrarySearchAsync(activeProjectType, txtSearch.Text);
        }

        void ToggleSidebar()
        {
            sidebarCollapsed = !sidebarCollapsed;
            if (sidebarCollapsed)
            {
                sideBody.Visibility = Visibility.Collapsed;
                btnSidebarToggle.Text = "";
                btnSidebarToggle.SetIcon(Icons.ChevronRight);
                Anim.To(sidebar, FrameworkElement.WidthProperty, SideMini, 340, Anim.InOut, 0, false);
            }
            else
            {
                btnSidebarToggle.Text = "Minimize";
                btnSidebarToggle.SetIcon(Icons.ChevronLeft);
                Anim.To(sidebar, FrameworkElement.WidthProperty, SideFull, 340, Anim.InOut, 0, false);
                sideBody.Visibility = Visibility.Visible;
                Anim.FadeIn(sideBody, 120, 0, 300);
            }
        }

        // fills the version picker of the left bar (default: the version selected on the Play tab)
        void PopulateLibVersions()
        {
            string keep = cmbLibVersion.SelectedItem ?? selectedVersion;
            loadingLibVersions = true;
            List<string> names = new List<string>();
            try { names = Store.Names(); }
            catch { }
            cmbLibVersion.SetItems(names);
            cmbLibVersion.Searchable = names.Count > 8;
            int i = keep != null ? names.IndexOf(keep) : -1;
            cmbLibVersion.SelectQuietly(i >= 0 ? i : (names.Count > 0 ? 0 : -1));
            loadingLibVersions = false;
        }

        void SelectSidebarVersion(string version)
        {
            int i = cmbLibVersion.IndexOf(version);
            if (i >= 0 && cmbLibVersion.SelectedIndex != i)
            {
                cmbLibVersion.SelectedIndex = i;   // its change event refreshes the bar and the cards
            }
            else
            {
                RefreshSidebar();
                ApplyCardStates();
            }
        }

        void UpdateFolderInfo()
        {
            string v = cmbLibVersion.SelectedItem;
            lblLibInfo.Text = v == null
                ? "Installs into the folder of the version you choose."
                : "Left bar: " + v + "   \u2022   " + VersionPaths.GetTargetFolder(v, activeProjectType);
        }

        void RefreshSidebar()
        {
            RefreshSidebarAsync();
        }

        // The list shows the real name of every mod / pack (not the file name). Reading names can take a
        // moment for big folders, so it happens in the background and the list is built when it's ready.
        async void RefreshSidebarAsync()
        {
            int gen = ++sideGen;
            string ver = cmbLibVersion.SelectedItem;
            string type = activeProjectType;
            string msg = null;
            string dir = null;
            List<InstalledEntry> entries = null;

            if (ver == null)
            {
                msg = "No Minecraft versions yet.";
            }
            else
            {
                try
                {
                    dir = VersionPaths.GetTargetFolder(ver, type);
                    string scanDir = dir;
                    entries = await Task.Run(delegate
                    {
                        List<InstalledEntry> l = InstalledScanner.Scan(scanDir, type);
                        InstalledNames.ResolveLocal(scanDir, l);
                        return l;
                    });
                }
                catch (Exception ex) { msg = "Couldn't read the folder: " + ex.Message; }
                if (gen != sideGen) return;
                if (entries != null && entries.Count == 0) msg = "Nothing installed yet.";
            }

            ShowSidebarEntries(msg, entries);
            UpdateFolderInfo();
            ApplyCardStates();
            if (msg != null || entries == null || dir == null) return;

            // second step: real names + project ids from Modrinth (needs internet, so it runs after the list is shown)
            try
            {
                bool changed = await InstalledNames.ResolveOnlineAsync(dir, entries);
                if (gen != sideGen) return;
                if (changed)
                {
                    foreach (InstalledEntry en in entries)
                    {
                        if (en.TitleBlock == null) continue;
                        en.TitleBlock.Text = en.Title;
                        en.TitleBlock.ToolTip = en.Title + "\n" + (en.FileName ?? en.DisplayName);
                    }
                }
                ApplyCardStates();
            }
            catch { }
        }

        void ShowSidebarEntries(string msg, List<InstalledEntry> entries)
        {
            sideList.Children.Clear();
            if (msg != null)
            {
                TextBlock l = Ui.Txt(msg, 13, T.Muted, false);
                l.TextWrapping = TextWrapping.Wrap;
                l.Margin = new Thickness(12, 10, 8, 0);
                sideList.Children.Add(l);
                Anim.FadeIn(l, 0, 8, 300);
                return;
            }

            bool showSwitch = activeProjectType != "modpack";   // a modpack file has nothing to switch on/off
            int i = 0;
            foreach (InstalledEntry entry in entries)
            {
                Border row = BuildSidebarRow(entry, showSwitch);
                sideList.Children.Add(row);
                Anim.FadeIn(row, Math.Min(i, 12) * 30, 8, 280);
                i++;
            }
        }

        Border BuildSidebarRow(InstalledEntry entry, bool showSwitch)
        {
            Border row = new Border();
            row.Height = 48;
            row.CornerRadius = new CornerRadius(12);
            row.Margin = new Thickness(0, 0, 0, 3);
            Ui.Hoverable(row, Color.FromArgb(0, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF), 0);

            Grid g = new Grid();
            g.Margin = new Thickness(14, 0, 12, 0);
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            SolidColorBrush nb = T.Br(entry.Enabled ? T.TextC : T.MutedC);
            TextBlock t = new TextBlock();
            t.Text = entry.Title ?? entry.DisplayName;
            t.FontSize = 13.5;
            t.Foreground = nb;
            t.VerticalAlignment = VerticalAlignment.Center;
            t.TextTrimming = TextTrimming.CharacterEllipsis;
            t.ToolTip = (entry.Title ?? entry.DisplayName) + "\n" + (entry.FileName ?? entry.DisplayName);
            entry.TitleBlock = t;
            g.Children.Add(t);

            if (showSwitch)
            {
                FxToggle sw = new FxToggle();
                sw.IsOn = entry.Enabled;
                sw.Margin = new Thickness(10, 0, 0, 0);
                Grid.SetColumn(sw, 1);
                sw.Toggled += delegate
                {
                    try
                    {
                        string np = InstalledScanner.SetEnabled(entry, sw.IsOn);
                        entry.FullPath = np;
                        entry.Enabled = sw.IsOn;
                    }
                    catch (Exception ex)
                    {
                        sw.SetOn(entry.Enabled, true);   // put the switch back
                        Msg.Info(this, "Installed",
                            "Couldn't " + (sw.IsOn ? "disable" : "enable") + " \"" + entry.DisplayName + "\":\n" + ex.Message +
                            "\n\nIf Minecraft is running, close it and try again.");
                    }
                    Anim.ColorTo(nb, entry.Enabled ? T.TextC : T.MutedC, 200);
                };
                g.Children.Add(sw);
            }
            row.Child = g;
            return row;
        }

        // ---------- "Install" / "Installed" state of the cards ----------
        bool IsInstalled(ModSearchItem item)
        {
            string v = cmbLibVersion.SelectedItem;
            if (v == null || item == null) return false;
            if (installedKeys.Contains(v + "|" + item.ProjectId)) return true;
            // remembered on disk, so it is still "Installed" after a restart
            try { return InstalledNames.HasProject(VersionPaths.GetTargetFolder(v, item.ProjectType), item.ProjectId); }
            catch { return false; }
        }

        void ApplyCardState(Border card)
        {
            LibCardRef r = card.Tag as LibCardRef;
            if (r == null) return;
            bool done = IsInstalled(r.Item);
            r.Button.Visibility = done ? Visibility.Collapsed : Visibility.Visible;
            if (done && r.Done.Visibility != Visibility.Visible)
            {
                r.Done.Visibility = Visibility.Visible;
                Anim.FadeIn(r.Done, 0, 6, 320);
            }
            else if (!done)
            {
                r.Done.Visibility = Visibility.Collapsed;
            }
        }

        void ApplyCardStates()
        {
            foreach (UIElement c in libStack.Children)
            {
                Border b = c as Border;
                if (b != null) ApplyCardState(b);
            }
        }

        // ---------- Modrinth search with endless scrolling ----------
        UIElement MakeNote(string text, bool error, bool spinner)
        {
            StackPanel p = new StackPanel();
            p.Orientation = Orientation.Horizontal;
            p.Margin = new Thickness(4, 14, 4, 14);
            if (spinner)
            {
                Spinner sp = new Spinner(22);
                sp.Margin = new Thickness(0, 0, 12, 0);
                p.Children.Add(sp);
            }
            TextBlock t = Ui.Txt(text, 14, error ? T.Danger : T.Muted, false);
            t.VerticalAlignment = VerticalAlignment.Center;
            p.Children.Add(t);
            return p;
        }

        async Task RunLibrarySearchAsync(string projectType, string query)
        {
            int myGen = ++searchGeneration;

            libHasMore = false;
            libFooter = null;
            libType = projectType;
            libQuery = query;
            libOffset = 0;
            libTotal = 0;

            // the first page of every tab is prepared in the background - show it straight away
            LibCache cached;
            if (string.IsNullOrWhiteSpace(query) && libCache.TryGetValue(projectType, out cached) && cached.Ready)
            {
                libStack.Children.Clear();
                libScroll.ScrollToTop();
                int ci = 0;
                foreach (Border c in cached.Cards)
                {
                    libStack.Children.Add(c);
                    ApplyCardState(c);
                    Anim.FadeIn(c, Math.Min(ci, 8) * 45, 14, 300);
                    ci++;
                }
                libOffset = cached.Page.Items.Count;
                libTotal = cached.Page.Total;
                libHasMore = libOffset < libTotal;
                return;
            }

            libStack.Children.Clear();
            libStack.Children.Add(MakeNote("Searching Modrinth...", false, true));

            try
            {
                ModSearchPage page = await ModrinthApi.SearchProjectsPageAsync(projectType, query, 0);
                if (myGen != searchGeneration) return;

                libStack.Children.Clear();
                libScroll.ScrollToTop();

                if (page.Items.Count == 0)
                {
                    libStack.Children.Add(MakeNote("No results found on Modrinth.", false, false));
                    return;
                }

                int i = 0;
                foreach (ModSearchItem item in page.Items)
                {
                    Border c = BuildLibraryCard(item, myGen);
                    libStack.Children.Add(c);
                    Anim.FadeIn(c, Math.Min(i, 8) * 55, 18, 380);
                    i++;
                }

                libOffset = page.Items.Count;
                libTotal = page.Total;
                libHasMore = libOffset < libTotal;
            }
            catch (Exception ex)
            {
                if (myGen != searchGeneration) return;
                libStack.Children.Clear();
                libStack.Children.Add(MakeNote("Error loading Modrinth: " + ex.Message, true, false));
            }
        }

        void CheckLibraryScroll()
        {
            if (!libHasMore || libLoadingMore) return;
            if (!IsVisible || libPage.Visibility != Visibility.Visible) return;
            if (DateTime.UtcNow < libRetryAt) return;
            if (libScroll.VerticalOffset + libScroll.ViewportHeight < libScroll.ExtentHeight - 600) return;
            LoadMoreLibraryAsync();
        }

        async void LoadMoreLibraryAsync()
        {
            if (libLoadingMore || !libHasMore) return;
            libLoadingMore = true;
            int myGen = searchGeneration;

            if (libFooter != null)
            {
                libStack.Children.Remove(libFooter);
                libFooter = null;
            }
            UIElement footer = MakeNote("Loading more...", false, true);
            libFooter = footer;
            libStack.Children.Add(footer);

            try
            {
                ModSearchPage page = await ModrinthApi.SearchProjectsPageAsync(libType, libQuery, libOffset);
                if (myGen != searchGeneration) return;   // a new search replaced the list meanwhile

                libStack.Children.Remove(footer);
                libFooter = null;

                int i = 0;
                foreach (ModSearchItem item in page.Items)
                {
                    Border c = BuildLibraryCard(item, myGen);
                    libStack.Children.Add(c);
                    Anim.FadeIn(c, Math.Min(i, 8) * 45, 14, 340);
                    i++;
                }

                libOffset += page.Items.Count;
                libTotal = page.Total;
                libHasMore = page.Items.Count > 0 && libOffset < libTotal;
            }
            catch (Exception ex)
            {
                if (myGen != searchGeneration) return;
                libStack.Children.Remove(footer);
                UIElement err = MakeNote("Couldn't load more: " + ex.Message + "  (retrying shortly)", true, false);
                libFooter = err;
                libStack.Children.Add(err);
                libRetryAt = DateTime.UtcNow.AddSeconds(5);
            }
            finally
            {
                libLoadingMore = false;
            }
        }

        Border BuildLibraryCard(ModSearchItem item, int gen)
        {
            Border card = new Border();
            card.CornerRadius = new CornerRadius(18);
            card.Padding = new Thickness(18);
            card.Margin = new Thickness(0, 0, 0, 12);
            card.BorderThickness = new Thickness(1);
            card.BorderBrush = T.Line;
            Ui.Hoverable(card, T.CardC, T.CardHiC, 2);

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // icon
            Grid iconHost = new Grid();
            iconHost.Width = 64;
            iconHost.Height = 64;
            iconHost.VerticalAlignment = VerticalAlignment.Top;
            iconHost.HorizontalAlignment = HorizontalAlignment.Left;
            Border ph = new Border();
            ph.CornerRadius = new CornerRadius(14);
            ph.Background = new SolidColorBrush(Color.FromRgb(0x26, 0x30, 0x48));
            string letter = string.IsNullOrWhiteSpace(item.Title) ? "M" : item.Title.Trim().Substring(0, 1).ToUpperInvariant();
            TextBlock lt = Ui.Txt(letter, 26, T.Accent, true);
            lt.HorizontalAlignment = HorizontalAlignment.Center;
            lt.VerticalAlignment = VerticalAlignment.Center;
            ph.Child = lt;
            System.Windows.Shapes.Rectangle pic = new System.Windows.Shapes.Rectangle();
            pic.RadiusX = 14;
            pic.RadiusY = 14;
            pic.Visibility = Visibility.Collapsed;
            iconHost.Children.Add(ph);
            iconHost.Children.Add(pic);
            g.Children.Add(iconHost);
            if (!string.IsNullOrWhiteSpace(item.IconUrl)) LoadCardIconAsync(pic, ph, item.IconUrl, gen);

            // text
            StackPanel tx = new StackPanel();
            tx.Margin = new Thickness(0, 0, 16, 0);
            TextBlock title = Ui.Txt(item.Title, 17, T.Text, true);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            TextBlock author = Ui.Txt("by " + (string.IsNullOrWhiteSpace(item.Author) ? "Unknown" : item.Author), 12.5, T.Accent, false);
            author.Margin = new Thickness(0, 2, 0, 6);
            TextBlock desc = Ui.Txt(item.Description, 13, T.Muted, false);
            desc.TextWrapping = TextWrapping.Wrap;
            desc.TextTrimming = TextTrimming.CharacterEllipsis;
            desc.MaxHeight = 38;
            tx.Children.Add(title);
            tx.Children.Add(author);
            tx.Children.Add(desc);
            Grid.SetColumn(tx, 1);
            g.Children.Add(tx);

            // action: Install button or "Installed"
            Grid act = new Grid();
            act.VerticalAlignment = VerticalAlignment.Center;
            FxButton btn = new FxButton("Install", BtnKind.Primary, Icons.Download, 14);
            btn.SetPad(new Thickness(20, 11, 22, 11));
            btn.Click += async delegate { await OnInstallClicked(item); };
            Border done = new Border();
            done.CornerRadius = new CornerRadius(12);
            done.Padding = new Thickness(18, 10, 20, 10);
            done.Background = T.Br(Color.FromArgb(0x24, 0x34, 0xD3, 0x99));
            done.BorderBrush = T.Br(Color.FromArgb(0x70, 0x34, 0xD3, 0x99));
            done.BorderThickness = new Thickness(1);
            done.Visibility = Visibility.Collapsed;
            StackPanel dp = new StackPanel();
            dp.Orientation = Orientation.Horizontal;
            SolidColorBrush ck = new SolidColorBrush(T.AccentC);
            FrameworkElement ci = Icons.Make(Icons.Check, 18, ck, 2.6);
            ci.VerticalAlignment = VerticalAlignment.Center;
            TextBlock dt = Ui.Txt("Installed", 14, T.Accent, true);
            dt.Margin = new Thickness(8, 0, 0, 0);
            dp.Children.Add(ci);
            dp.Children.Add(dt);
            done.Child = dp;
            Anim.Xf(done);
            act.Children.Add(btn);
            act.Children.Add(done);
            Grid.SetColumn(act, 2);
            g.Children.Add(act);

            card.Child = g;

            LibCardRef cr = new LibCardRef();
            cr.Item = item;
            cr.Button = btn;
            cr.Done = done;
            card.Tag = cr;
            ApplyCardState(card);
            return card;
        }

        async void LoadCardIconAsync(System.Windows.Shapes.Rectangle pic, Border placeholder, string url, int gen)
        {
            BitmapSource img = await Ui.LoadImageAsync(url);
            if (img == null || (gen >= 0 && gen != searchGeneration)) return;
            pic.Fill = new ImageBrush(img);
            pic.Visibility = Visibility.Visible;
            placeholder.Visibility = Visibility.Collapsed;
            Anim.FadeIn(pic, 0, 0, 300);
        }

        // Loads the first page of Mods / Resource Packs / Modpacks / Shaders (and builds their cards) in the
        // background right after start-up, so opening a tab is instant.
        async void PrefetchLibrariesAsync()
        {
            await Task.Delay(800);
            foreach (string t in new string[] { "mod", "resourcepack", "modpack", "shader" })
            {
                try
                {
                    ModSearchPage page = await ModrinthApi.SearchProjectsPageAsync(t, "", 0);
                    if (page == null || page.Items.Count == 0) continue;

                    LibCache c = new LibCache();
                    c.Page = page;
                    foreach (ModSearchItem item in page.Items)
                    {
                        c.Cards.Add(BuildLibraryCard(item, -1));
                        await Task.Delay(1);   // one card at a time so the window never freezes
                    }
                    c.Ready = true;
                    libCache[t] = c;
                }
                catch { }
            }
        }

        async Task OnInstallClicked(ModSearchItem item)
        {
            List<string> versions;
            try { versions = Store.Names(); }
            catch { versions = new List<string>(); }

            if (versions.Count == 0)
            {
                Msg.Info(this, "Which Version?", "There are no Minecraft versions yet.\nAsk an admin to add one first.");
                return;
            }

            PickVersionWindow pick = new PickVersionWindow(versions, item.Title, cmbLibVersion.SelectedItem);
            if (pick.ShowOn(this) != true) return;
            string chosen = pick.SelectedVersion;
            if (string.IsNullOrEmpty(chosen)) return;

            InstallModWindow dlg = new InstallModWindow(item, chosen);
            if (dlg.ShowOn(this) != true) return;

            // installed: the button goes away and the item appears in the left bar
            installedKeys.Add(chosen + "|" + item.ProjectId);
            SelectSidebarVersion(chosen);
            await Task.Delay(1);
        }

        // ================================================================= ADMIN
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            Key k = e.Key == Key.System ? e.SystemKey : e.Key;
            if (k == Key.R) rDown = true;
            if (k == Key.D4 || k == Key.NumPad4) fourDown = true;

            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0 && rDown && fourDown)
            {
                rDown = false;
                fourDown = false;
                e.Handled = true;
                AdminGate();
                return;
            }
            base.OnPreviewKeyDown(e);
        }

        protected override void OnPreviewKeyUp(KeyEventArgs e)
        {
            Key k = e.Key == Key.System ? e.SystemKey : e.Key;
            if (k == Key.R) rDown = false;
            if (k == Key.D4 || k == Key.NumPad4) fourDown = false;
            base.OnPreviewKeyUp(e);
        }

        void AdminGate()
        {
            if (AccessConfig.NormalUser) return;   // normal users have no admin mode and no password

            if (admin)
            {
                AdminMenuWindow m = new AdminMenuWindow();
                m.ShowOn(this);
                if (m.Choice == AdminMenuWindow.TurnOff)
                {
                    admin = false;
                    RefreshPlayState();
                }
                else if (m.Choice == AdminMenuWindow.ChangePw)
                {
                    PasswordSetupWindow s = new PasswordSetupWindow(true);
                    if (s.ShowOn(this) == true && AccessConfig.SetAdmin(s.NewPassword))
                        Msg.Info(this, "Admin mode", "Password changed.");
                }
                return;
            }

            PasswordWindow pf = new PasswordWindow();
            if (pf.ShowOn(this) == true)
            {
                admin = true;
                RefreshPlayState();
                Msg.Info(this, "Admin mode", "Admin mode enabled.");
            }
        }

        // ================================================================= DETECT MINECRAFT FROM OTHER LAUNCHERS (admin only)
        void StartMinecraftDetection()
        {
            detectTimer = new DispatcherTimer();
            detectTimer.Interval = TimeSpan.FromMilliseconds(4000);
            detectTimer.Tick += async delegate { await DetectMinecraftTick(); };
            detectTimer.Start();
        }

        async Task DetectMinecraftTick()
        {
            if (detectBusy) return;
            // not admin and not launching ourselves -> do nothing at all
            if (!admin && !isLaunching) return;

            detectBusy = true;
            bool offer = false;
            McProc toOffer = null;
            try
            {
                List<McProc> found = await Task.Run(() => McDetector.Find());

                // forget PIDs of processes that have exited
                seenMcPids.RemoveWhere(delegate (int pid) { return !found.Any(x => x.Pid == pid); });

                // Minecraft started by THIS launcher is never offered
                if (isLaunching)
                {
                    foreach (McProc f in found) seenMcPids.Add(f.Pid);
                }
                else if (admin && IsVisible && Application.Current.Windows.OfType<Window>().Count(w => w.IsVisible) <= 1)
                {
                    foreach (McProc f in found)
                    {
                        if (seenMcPids.Contains(f.Pid)) continue;
                        seenMcPids.Add(f.Pid);
                        toOffer = f;
                        offer = true;
                        break;
                    }
                }
            }
            catch { }
            finally { detectBusy = false; }

            if (offer && toOffer != null) OfferDetectedCommand(toOffer);
        }

        void OfferDetectedCommand(McProc p)
        {
            DetectedWindow d = new DetectedWindow();
            if (d.ShowOn(this) != true) return;

            string cmd = McDetector.Sanitize(p.CommandLine);
            string name = McDetector.SuggestName(cmd);

            EditorWindow f = new EditorWindow("Add Minecraft Version", "Add", name, cmd, null);
            if (f.ShowOn(this) != true) return;
            try
            {
                Store.Write(f.VersionName, f.Command);
                LoadList(f.VersionName);
                if (f.Command.Length > 8000)
                    Msg.Info(this, "Minecraft Launcher",
                        "This command is longer than 8000 characters. Windows may refuse to run a .bat line this long.");
            }
            catch (Exception ex)
            {
                Msg.Info(this, "Minecraft Launcher", "Couldn't save the version:\n" + ex.Message);
            }
        }
    }
}
