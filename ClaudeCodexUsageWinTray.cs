// ClaudeCodexUsageWinTray
// build: csc /nologo /target:winexe /optimize /win32icon:assets\icon.ico /resource:assets\banner.png,banner.png /r:System.Web.Extensions.dll /out:ClaudeCodexUsageWinTray.exe ClaudeCodexUsageWinTray.cs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ClaudeCodexUsageWinTray")]
[assembly: AssemblyProduct("ClaudeCodexUsageWinTray")]
[assembly: AssemblyVersion("0.4.1.0")]

class Win
{
    public double Pct = -1;          // -1 = 데이터 없음
    public DateTimeOffset? Reset;
    public string Label;
    public Win(string label) { Label = label; }
    public double Now { get { return Reset.HasValue && Reset.Value < DateTimeOffset.Now ? 0 : Pct; } }
}

// Login = 로그인 정보 없음(설치 안 했거나 로그인 안 함), Limited = 요청이 많아 잠시 쉬는 중
enum State { Checking, Ok, Login, Relogin, Error, Limited }

// 로그인하는 방법: CLI 명령 / 데스크톱 앱 열기 / 설치 페이지 열기
enum Setup { None, Cli, App }

class Svc
{
    public string Name, Cli, LoginArgs, AppScheme, AltScheme, Download; public Color Brand;
    public List<Win> Wins = new List<Win>();
    public string Error, Plan; public DateTime Updated, Checked, NextAt;
    public State State;
    public int Backoff;   // 429를 받으면 늘어나는 조회 간격(분)
    public DateTime ApiAt;   // 사용량 API로 마지막에 받은 때 (statusLine 값과 어느 쪽이 최신인지 가른다)
    public Setup How; public string HowTarget;   // 로그인 방법과 그 대상(CLI 경로나 앱 주소)
    public bool Shown { get { return State != State.Login; } }   // 로그인 정보가 있는 서비스만 화면에 그린다
    public Win Short { get { var w = Wins; return w.Count > 0 ? w[0] : null; } }   // 갱신 스레드가 목록을 바꿔치기해도 안전하게
    public Win Week { get { var w = Wins; return w.Count > 1 ? w[1] : null; } }
}

// 로그인이 필요할 때. Missing = 로그인 정보 없음, 아니면 인증 만료
class AuthError : Exception
{
    public readonly bool Missing;
    public AuthError(string message, bool missing) : base(message) { Missing = missing; }
}

static class Api
{
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    // CLI·데스크톱 앱과 같은 곳을 본다 (CLAUDE_CONFIG_DIR / CODEX_HOME 을 바꿔 쓰는 경우 포함)
    public static readonly string ClaudeDir = Dir("CLAUDE_CONFIG_DIR", ".claude");
    public static readonly string ClaudeCred = Path.Combine(ClaudeDir, ".credentials.json");
    public static readonly string SessionLabel = L.T("현재 세션 (5시간)", "Current session (5h)"), WeekLabel = L.T("주간 · 전체 모델", "Weekly · all models");
    public static readonly string CodexAuth = Path.Combine(Dir("CODEX_HOME", ".codex"), "auth.json");

    static string Dir(string env, string name)
    {
        var v = Environment.GetEnvironmentVariable(env);
        return string.IsNullOrEmpty(v) ? Path.Combine(Home, name) : v;
    }

    public static Dictionary<string, object> D(object o) { return o as Dictionary<string, object>; }
    static double Num(object o) { return o == null ? -1 : Convert.ToDouble(o); }
    public static Dictionary<string, object> Read(string path) { return File.Exists(path) ? D(Json.DeserializeObject(File.ReadAllText(path))) : null; }
    public static Dictionary<string, object> Part(Dictionary<string, object> root, string key) { return root != null && root.ContainsKey(key) ? D(root[key]) : null; }
    static AuthError Expired(string name) { return new AuthError(L.T(name + " 인증이 만료되었습니다. 다시 로그인해 주세요.", name + " sign-in has expired. Please sign in again."), false); }

    // 네트워크 없이 로그인 정보가 있는지만 본다 (시작할 때 화면 구성용)
    public static bool HasLogin(string path, string key)
    {
        try { return Part(Read(path), key) != null; } catch { return File.Exists(path); }
    }

    static string Http(string method, string url, Dictionary<string, string> headers, string body)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = method; req.Timeout = 15000; req.UserAgent = "ClaudeCodexUsageWinTray";
        req.Accept = "application/json";
        if (headers != null) foreach (var h in headers) req.Headers[h.Key] = h.Value;
        if (body != null)
        {
            req.ContentType = "application/json";
            var b = Encoding.UTF8.GetBytes(body);
            using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
        }
        using (var res = req.GetResponse())
        using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8)) return r.ReadToEnd();
    }

    public static int Status(WebException e)
    {
        var r = e.Response as HttpWebResponse;
        return r == null ? 0 : (int)r.StatusCode;
    }

    // 토큰을 갱신하고도 401이면 다시 로그인해야 한다
    static string AfterRefresh(Func<string> call, string name)
    {
        try { return call(); }
        catch (WebException e) { if (Status(e) == 401) throw Expired(name); throw; }
    }

    // CLI·앱과 같은 파일을 쓰므로 임시 파일에 쓴 뒤 한 번에 교체한다 (잠겨 있으면 잠깐 기다렸다 다시)
    // pretty면 사람이 고치는 설정 파일답게 들여쓰기해서 쓴다
    public static void SaveJson(string path, Dictionary<string, object> root, bool pretty = false)
    {
        var tmp = path + ".ccuwt.tmp";
        File.WriteAllText(tmp, pretty ? Pretty(root) : Json.Serialize(root), new UTF8Encoding(false));
        for (int i = 0; ; i++)
        {
            try { if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path); return; }
            catch (IOException) { if (i >= 9) { File.Delete(tmp); throw; } Thread.Sleep(100); }
        }
    }

    // Claude Code가 쓰는 모양(2칸 들여쓰기, 한글 그대로)으로 JSON을 쓴다. 기존 키 순서는 그대로 남는다
    public static string Pretty(object v)
    {
        var sb = new StringBuilder(); Write(sb, v, ""); return sb.Append('\n').ToString();
    }

    static void Write(StringBuilder sb, object v, string ind)
    {
        var d = D(v); var a = v as System.Collections.IList;
        string inner = ind + "  ";
        if (d != null)
        {
            if (d.Count == 0) { sb.Append("{}"); return; }
            sb.Append("{\n"); int i = 0;
            foreach (var kv in d)
            {
                sb.Append(inner); Str(sb, kv.Key); sb.Append(": "); Write(sb, kv.Value, inner);
                sb.Append(++i < d.Count ? ",\n" : "\n");
            }
            sb.Append(ind).Append('}');
        }
        else if (a != null)
        {
            if (a.Count == 0) { sb.Append("[]"); return; }
            sb.Append("[\n");
            for (int i = 0; i < a.Count; i++) { sb.Append(inner); Write(sb, a[i], inner); sb.Append(i + 1 < a.Count ? ",\n" : "\n"); }
            sb.Append(ind).Append(']');
        }
        else if (v == null) sb.Append("null");
        else if (v is string) Str(sb, (string)v);
        else if (v is bool) sb.Append((bool)v ? "true" : "false");
        else if (v is double) sb.Append(((double)v).ToString("R", CultureInfo.InvariantCulture));
        else sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
    }

    static void Str(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default: if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4")); else sb.Append(c); break;
            }
        sb.Append('"');
    }

    // ---------------- Claude ----------------
    const string ClaudeClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    static readonly string[] ClaudeTokenUrls = { "https://platform.claude.com/v1/oauth/token", "https://console.anthropic.com/v1/oauth/token" };

    public static void Claude(Svc s)
    {
        var root = Read(ClaudeCred); var o = Part(root, "claudeAiOauth");
        if (o == null) throw new AuthError(L.T("Claude Code에 로그인되어 있지 않습니다.", "Not signed in to Claude Code."), true);
        s.Plan = o.ContainsKey("subscriptionType") ? o["subscriptionType"] as string : null;
        string token = o["accessToken"] as string, body;
        try { body = ClaudeUsage(token); }
        catch (WebException e)
        {
            if (Status(e) != 401) throw;
            // 그사이 CLI·앱이 토큰을 바꿔 놨으면 그걸 쓰고, 그대로일 때만 직접 갱신한다 (서로 덮어쓰지 않게)
            root = Read(ClaudeCred); o = Part(root, "claudeAiOauth");
            if (o == null) throw new AuthError(L.T("Claude Code에 로그인되어 있지 않습니다.", "Not signed in to Claude Code."), true);
            if (o["accessToken"] as string == token) RefreshClaude(root, o);
            body = AfterRefresh(() => ClaudeUsage(o["accessToken"] as string), "Claude");
        }
        var u = D(Json.DeserializeObject(body));
        var wins = new List<Win>();
        Add(wins, u, "five_hour", SessionLabel);
        Add(wins, u, "seven_day", WeekLabel);
        Add(wins, u, "seven_day_opus", L.T("주간 · Opus", "Weekly · Opus"));
        Add(wins, u, "seven_day_sonnet", L.T("주간 · Sonnet", "Weekly · Sonnet"));
        s.Wins = wins;
    }

    // 네트워크 없이 요금제만 다시 읽는다 (statusLine 값만 쓸 때)
    public static void ClaudePlan(Svc s)
    {
        try { var o = Part(Read(ClaudeCred), "claudeAiOauth"); if (o != null && o.ContainsKey("subscriptionType")) s.Plan = o["subscriptionType"] as string; }
        catch { }
    }

    static void Add(List<Win> wins, Dictionary<string, object> u, string key, string label)
    {
        var w = new Win(label);
        var d = u.ContainsKey(key) ? D(u[key]) : null;
        if (d == null) { if (key.StartsWith("seven_day_")) return; }
        else
        {
            w.Pct = Num(d["utilization"]);
            var r = d.ContainsKey("resets_at") ? d["resets_at"] as string : null;
            if (r != null) w.Reset = DateTimeOffset.Parse(r, CultureInfo.InvariantCulture).ToLocalTime();
        }
        wins.Add(w);
    }

    static string ClaudeUsage(string token)
    {
        return Http("GET", "https://api.anthropic.com/api/oauth/usage", new Dictionary<string, string> {
            { "Authorization", "Bearer " + token }, { "anthropic-beta", "oauth-2025-04-20" } }, null);
    }

    static void RefreshClaude(Dictionary<string, object> root, Dictionary<string, object> o)
    {
        if (!o.ContainsKey("refreshToken")) throw Expired("Claude");
        var req = Json.Serialize(new Dictionary<string, object> {
            { "grant_type", "refresh_token" }, { "refresh_token", o["refreshToken"] }, { "client_id", ClaudeClientId } });
        WebException last = null; bool rejected = false;
        foreach (var url in ClaudeTokenUrls)
        {
            try
            {
                var r = D(Json.DeserializeObject(Http("POST", url, null, req)));
                o["accessToken"] = r["access_token"];
                if (r.ContainsKey("refresh_token")) o["refreshToken"] = r["refresh_token"];
                o["expiresAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Convert.ToInt64(r["expires_in"]) * 1000;
                SaveJson(ClaudeCred, root);
                return;
            }
            catch (WebException e) { last = e; rejected |= Status(e) == 400 || Status(e) == 401; }
        }
        if (rejected) throw Expired("Claude");
        throw last;
    }

    // ---------------- Codex ----------------
    const string CodexClientId = "app_EMoamEEZ73f0CkXaXp7hrann";

    public static void Codex(Svc s)
    {
        var root = Read(CodexAuth); var t = Part(root, "tokens");
        if (t == null) throw new AuthError(L.T("Codex에 ChatGPT 계정으로 로그인되어 있지 않습니다.", "Codex isn't signed in with a ChatGPT account."), true);
        string token = t["access_token"] as string, body;
        try { body = CodexUsage(t); }
        catch (WebException e)
        {
            if (Status(e) != 401) throw;
            root = Read(CodexAuth); t = Part(root, "tokens");
            if (t == null) throw new AuthError(L.T("Codex에 ChatGPT 계정으로 로그인되어 있지 않습니다.", "Codex isn't signed in with a ChatGPT account."), true);
            if (t["access_token"] as string == token) RefreshCodex(root, t);
            body = AfterRefresh(() => CodexUsage(t), "Codex");
        }
        var u = D(Json.DeserializeObject(body));
        s.Plan = u.ContainsKey("plan_type") ? u["plan_type"] as string : null;
        var rl = u.ContainsKey("rate_limit") ? D(u["rate_limit"]) : null;
        var wins = new List<Win>();
        wins.Add(CodexWin(rl == null ? null : D(rl["primary_window"]), L.T("현재 세션 (5시간)", "Current session (5h)")));
        wins.Add(CodexWin(rl == null ? null : D(rl["secondary_window"]), L.T("주간", "Weekly")));
        s.Wins = wins;
    }

    static Win CodexWin(Dictionary<string, object> d, string label)
    {
        var w = new Win(label);
        if (d == null) return w;
        w.Pct = Num(d["used_percent"]);
        if (d.ContainsKey("reset_at") && d["reset_at"] != null)
            w.Reset = DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(d["reset_at"])).ToLocalTime();
        return w;
    }

    static string CodexUsage(Dictionary<string, object> t)
    {
        return Http("GET", "https://chatgpt.com/backend-api/wham/usage", new Dictionary<string, string> {
            { "Authorization", "Bearer " + t["access_token"] }, { "ChatGPT-Account-Id", t["account_id"] as string } }, null);
    }

    static void RefreshCodex(Dictionary<string, object> root, Dictionary<string, object> t)
    {
        if (!t.ContainsKey("refresh_token")) throw Expired("Codex");
        try
        {
            var req = Json.Serialize(new Dictionary<string, object> {
                { "client_id", CodexClientId }, { "grant_type", "refresh_token" }, { "refresh_token", t["refresh_token"] }, { "scope", "openid profile email" } });
            var r = D(Json.DeserializeObject(Http("POST", "https://auth.openai.com/oauth/token", null, req)));
            foreach (var k in new[] { "access_token", "refresh_token", "id_token" }) if (r.ContainsKey(k)) t[k] = r[k];
            root["last_refresh"] = DateTime.UtcNow.ToString("o");
            SaveJson(CodexAuth, root);
        }
        catch (WebException e) { if (Status(e) == 400 || Status(e) == 401) throw Expired("Codex"); throw; }
    }
}

// Claude Code statusLine에서 사용량 받기.
// Claude Code는 응답을 받을 때마다 statusLine 명령에 rate_limits(5시간·주간 사용률)를 넘겨준다.
// 그 명령으로 이 exe를 연결해 두면 Claude Code를 쓰는 동안은 사용량 API를 거의 부르지 않아도 된다 (요청 제한에 덜 걸리고 숫자도 바로 바뀐다)
static class StatusLine
{
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeCodexUsageWinTray");
    public static readonly string DataFile = Path.Combine(Folder, "claude-usage.json");
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(15);   // 이보다 오래되면 다시 API로 확인한다 (claude.ai 웹·앱 사용분도 반영되게)
    public static string Settings { get { return Path.Combine(Api.ClaudeDir, "settings.json"); } }
    const string Flag = "--statusline", Pipe = "--statusline-pipe | ";

    public class Snap { public DateTime At; public Win Five, Week; }

    // ---- Claude Code가 실행하는 쪽: 화면 없이 바로 끝나야 한다 ----
    // stdin JSON에서 rate_limits만 남긴다 (나머지에는 작업 경로 등이 있다). pipe면 받은 JSON을 그대로 다음 명령(원래 쓰던 statusLine)에 넘긴다
    public static void Run(bool pipe)
    {
        string input = "";
        try { using (var r = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false))) input = r.ReadToEnd(); } catch { }
        try { Record(Api.D(Json.DeserializeObject(input))); } catch { }
        if (pipe) try { using (var o = Console.OpenStandardOutput()) { var b = new UTF8Encoding(false).GetBytes(input); o.Write(b, 0, b.Length); } } catch { }
    }

    // 세션이 여러 개면 쉬고 있던 세션이 예전 값을 다시 넘길 수 있다: 칸마다 리셋 시각이 늦은 쪽, 같으면 사용률이 큰 쪽만 받는다
    static void Record(Dictionary<string, object> input)
    {
        var rl = Api.Part(input, "rate_limits");
        if (rl == null) return;
        Dictionary<string, object> old = null;
        try { old = Api.Read(DataFile); } catch { }
        if (old != null && !Same(old.ContainsKey("dir") ? old["dir"] as string : null, Api.ClaudeDir)) old = null;   // 다른 계정 폴더의 값이면 버린다
        var kept = old != null ? Api.Part(old, "rate_limits") : null;
        var merged = new Dictionary<string, object>();
        bool any = false;
        foreach (var key in new[] { "five_hour", "seven_day" })
        {
            var n = Api.Part(rl, key); var o = kept != null ? Api.Part(kept, key) : null;
            if (n == null || Pct(n) < 0) { if (o != null) merged[key] = o; continue; }
            long nr = Reset(n), or = o == null ? long.MinValue : Reset(o);
            if (o == null || nr > or || (nr == or && Pct(n) >= Pct(o))) { merged[key] = n; any = true; }
            else merged[key] = o;
        }
        if (!any) return;   // 새 정보가 없으면 시각도 올리지 않는다 (그래야 "최근 값"이 정말 최근이다)
        var root = new Dictionary<string, object> { { "dir", Api.ClaudeDir }, { "at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, { "rate_limits", merged } };
        Directory.CreateDirectory(Folder);
        var tmp = DataFile + "." + Process.GetCurrentProcess().Id + ".tmp";
        File.WriteAllText(tmp, Json.Serialize(root), new UTF8Encoding(false));
        try { if (File.Exists(DataFile)) File.Replace(tmp, DataFile, null); else File.Move(tmp, DataFile); }
        catch { try { File.Delete(tmp); } catch { } }   // 동시에 쓰거나 앱이 읽는 중이면 이번 값은 넘긴다 (곧 다음 값이 온다)
    }

    static bool Same(string a, string b)
    {
        try { return a != null && string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    static double Pct(Dictionary<string, object> w)
    {
        try { var v = w.ContainsKey("used_percentage") ? w["used_percentage"] : null; return v == null ? -1 : Convert.ToDouble(v, CultureInfo.InvariantCulture); }
        catch { return -1; }
    }

    // 문서상 Unix 초. 혹시 문자열(숫자·ISO 시각)로 와도 받는다. 없으면 long.MinValue
    static long Reset(Dictionary<string, object> w)
    {
        var v = w.ContainsKey("resets_at") ? w["resets_at"] : null;
        if (v == null) return long.MinValue;
        var str = v as string;
        if (str == null) return Convert.ToInt64(v, CultureInfo.InvariantCulture);
        long n; if (long.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
        DateTimeOffset t; if (DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t)) return t.ToUnixTimeSeconds();
        return long.MinValue;
    }

    // ---- 앱 쪽 ----
    // 같은 계정 폴더에서 온 값만. 없거나 못 읽으면 null
    public static Snap Read()
    {
        try
        {
            var d = Api.Read(DataFile);
            if (d == null || !Same(d.ContainsKey("dir") ? d["dir"] as string : null, Api.ClaudeDir)) return null;
            var rl = Api.Part(d, "rate_limits");
            return new Snap { At = DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(d["at"])).LocalDateTime,
                Five = ToWin(Api.Part(rl, "five_hour"), Api.SessionLabel), Week = ToWin(Api.Part(rl, "seven_day"), Api.WeekLabel) };
        }
        catch { return null; }
    }

    public static bool IsFresh(Snap s) { return s != null && DateTime.Now - s.At < Fresh; }

    static Win ToWin(Dictionary<string, object> d, string label)
    {
        if (d == null || Pct(d) < 0) return null;
        var w = new Win(label) { Pct = Pct(d) };
        long r = Reset(d);
        if (r != long.MinValue) w.Reset = DateTimeOffset.FromUnixTimeSeconds(r).ToLocalTime();
        return w;
    }

    // 5시간·주간 칸만 바꾸고, API에서만 오는 주간 Opus/Sonnet 칸은 그대로 둔다. API 값이 더 최근이면 숫자는 건드리지 않는다
    public static void Apply(Svc s, Snap snap)
    {
        if (snap.At > s.ApiAt)
        {
            var wins = new List<Win>(s.Wins);
            if (wins.Count < 1) wins.Add(new Win(Api.SessionLabel));
            if (wins.Count < 2) wins.Add(new Win(Api.WeekLabel));
            if (snap.Five != null) wins[0] = snap.Five;
            if (snap.Week != null) wins[1] = snap.Week;
            s.Wins = wins;
            if (snap.At > s.Updated) s.Updated = snap.At;
        }
        s.Error = null; s.State = State.Ok;
    }

    // ---- ~/.claude/settings.json 연결 ----
    static string Command(Dictionary<string, object> root)
    {
        var sl = Api.Part(root, "statusLine");
        return sl != null && sl.ContainsKey("command") ? sl["command"] as string : null;
    }

    public static bool Linked
    {
        get { try { var c = Command(Api.Read(Settings)); return c != null && c.Contains(Flag); } catch { return false; } }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetShortPathName(string path, StringBuilder buf, int size);

    // Windows의 Claude Code는 Git Bash(없으면 PowerShell)로 실행한다: 두 셸 모두 되도록 따옴표 없는 경로(공백이 있으면 8.3 짧은 이름)에 / 를 쓴다
    static string Me(bool pipe)
    {
        var exe = Application.ExecutablePath;
        if (exe.Contains(" ")) { var sb = new StringBuilder(520); if (GetShortPathName(exe, sb, sb.Capacity) > 0) exe = sb.ToString(); }
        exe = exe.Replace('\\', '/');
        if (exe.Contains(" ")) exe = "\"" + exe + "\"";   // 짧은 이름이 꺼진 드라이브: Git Bash에서만 된다
        return exe + " " + (pipe ? Pipe : Flag);
    }

    // 켜기: 원래 쓰던 statusLine이 있으면 그 앞에 끼워 넣어(받은 JSON을 그대로 넘긴다) 화면은 그대로 둔다
    public static void Link()
    {
        var root = File.Exists(Settings) ? Api.Read(Settings) : new Dictionary<string, object>();
        if (root == null) throw new InvalidDataException(L.T("settings.json 형식을 알 수 없습니다.", "Unrecognized settings.json format."));
        var old = Command(root);
        if (old != null && old.Contains(Flag)) return;
        var sl = Api.Part(root, "statusLine");
        if (sl != null && !string.IsNullOrWhiteSpace(old)) sl["command"] = Me(true) + old;
        else root["statusLine"] = new Dictionary<string, object> { { "type", "command" }, { "command", Me(false) } };
        Save(root);
    }

    // 끄기: 끼워 넣은 부분만 떼고, 원래 없었으면 statusLine 항목을 지운다
    public static void Unlink()
    {
        var root = Api.Read(Settings); var c = Command(root);
        if (c == null || !c.Contains(Flag)) return;
        int i = c.IndexOf(Pipe);
        if (i >= 0) Api.Part(root, "statusLine")["command"] = c.Substring(i + Pipe.Length);
        else root.Remove("statusLine");
        Save(root);
    }

    static void Save(Dictionary<string, object> root)
    {
        if (File.Exists(Settings)) File.Copy(Settings, Settings + ".ccuwt.bak", true);
        else Directory.CreateDirectory(Api.ClaudeDir);
        Api.SaveJson(Settings, root, true);
        Directory.CreateDirectory(Folder);   // 앱이 이 폴더를 지켜본다
    }
}

// 화면 문구: Windows 표시 언어가 한국어면 한국어, 그 밖에는 영어
static class L
{
    public static readonly bool Ko = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko";
    public static string T(string ko, string en) { return Ko ? ko : en; }
}

static class Theme
{
    public static bool Light
    {
        get
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                return k != null && (k.GetValue("SystemUsesLightTheme") as int?) == 1;
        }
    }
    public static Color Fg { get { return Light ? Color.FromArgb(28, 28, 28) : Color.White; } }
    public static Color Warn = Color.FromArgb(232, 72, 85);

    // 오류 중이면 마지막 값을 흐리게 보여 준다
    public static Color Dim(Color c, bool dim) { return dim ? Color.FromArgb(140, c) : c; }

    // 요청 제한 중이면 남은 시간을 그때그때 계산해서 보여 준다
    public static int Left(Svc s) { return Math.Max(1, (int)Math.Ceiling((s.NextAt - DateTime.Now).TotalMinutes)); }
    public static string Message(Svc s)
    {
        if (s.State != State.Limited) return s.Error;
        return L.T("요청이 많아 잠시 쉬는 중입니다. " + Left(s) + "분 뒤에 다시 확인합니다.", "Too many requests. Trying again in " + Left(s) + " min.");
    }
}

// 클릭하면 뜨는 창의 "이 PC" 섹션: CPU·메모리, 디스크별 남은 용량.
// 창이 열려 있는 동안만 1초마다 잰다 (닫으면 쿼리도 닫아 아무것도 돌지 않는다). 관리자 권한 없이 읽는 값만 쓴다.
// CPU는 두 번 재야 나오므로 연 뒤 첫 1초 동안은 "–"로 보인다
class SysMon
{
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhOpenQuery(string source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out Value value);
    [DllImport("pdh.dll")] static extern int PdhCloseQuery(IntPtr query);
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MemStatus m);

    // PDH_FMT_COUNTERVALUE: 상태(4바이트) 뒤 8바이트 정렬된 double. 32·64비트 모두 16바이트
    [StructLayout(LayoutKind.Explicit)] struct Value { [FieldOffset(0)] public int Status; [FieldOffset(8)] public double Double; }
    [StructLayout(LayoutKind.Sequential)] class MemStatus { public uint Length = 64, Load; public ulong Total, Avail, PageTotal, PageAvail, VirtTotal, VirtAvail, ExtAvail; }
    const uint Double = 0x200, NoCap100 = 0x8000;

    public class Disk { public string Name; public double Free, Total; }

    IntPtr query, cpu;

    // -1 = 아직 모름 (그릴 때 "–")
    public double Cpu = -1, MemUsed = -1, MemTotal = -1;
    public List<Disk> Disks = new List<Disk>();   // 통째로 바꿔 끼운다 (그리는 쪽은 받은 목록만 본다)

    // CPU 측정은 백그라운드에서 한다: 프로세스에서 처음 카운터를 추가할 때 이름표를 읽느라 1~2초 걸린다 (그다음부터는 수십 ms).
    // gen은 열고 닫을 때마다 바뀌어서, 늦게 끝난 작업이 새로 연 쿼리를 건드리지 못하게 한다
    readonly object gate = new object();
    int gen, busy;
    DateTime collectedAt;
    public Action Changed;   // 백그라운드에서 새 값을 얻었을 때 (화면을 바로 다시 그리게)

    void Notify() { var c = Changed; if (c != null) c(); }

    public void Start()
    {
        int my = Interlocked.Increment(ref gen);
        Cpu = -1;
        Static();   // 메모리·디스크 용량은 금방 읽히니 창이 뜨자마자 보이게 바로 읽는다
        ThreadPool.QueueUserWorkItem(delegate { try { lock (gate) { if (my == gen) { Close(); Open(); } } } catch { } });   // 스레드풀 예외는 앱을 끝내므로 삼킨다
    }

    public void Stop()
    {
        int my = Interlocked.Increment(ref gen);
        Cpu = -1;
        ThreadPool.QueueUserWorkItem(delegate { try { lock (gate) { if (my == gen) Close(); } } catch { } });
    }

    // 1초 타이머에서만 부른다. 앞 측정이 아직 안 끝났으면 이번은 건너뛴다
    public void Sample()
    {
        int my = gen;
        if (Interlocked.Exchange(ref busy, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try { bool done = false; lock (gate) { if (my == gen) { Collect(); done = true; } } if (done) Notify(); }
            catch { }
            finally { busy = 0; }
        });
    }

    void Open()
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out query) != 0) { query = IntPtr.Zero; return; }
        // 작업 관리자와 같은 값(% Processor Utility). 없는 Windows면 예전 방식
        if (PdhAddEnglishCounter(query, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out cpu) != 0
            && PdhAddEnglishCounter(query, @"\Processor(_Total)\% Processor Time", IntPtr.Zero, out cpu) != 0) cpu = IntPtr.Zero;
        PdhCollectQueryData(query); collectedAt = DateTime.UtcNow;   // 기준값
    }

    void Close()
    {
        if (query != IntPtr.Zero) PdhCloseQuery(query);
        query = cpu = IntPtr.Zero;
    }

    void Collect()
    {
        // 처음 열 때 Open이 늦게 끝나면 기준값 직후라 간격이 너무 짧아 값이 튄다: 그땐 다음 번에 잰다
        if (query != IntPtr.Zero && (DateTime.UtcNow - collectedAt).TotalMilliseconds >= 500 && PdhCollectQueryData(query) == 0)
        {
            collectedAt = DateTime.UtcNow;
            Value v;
            if (cpu != IntPtr.Zero && PdhGetFormattedCounterValue(cpu, Double | NoCap100, IntPtr.Zero, out v) == 0 && (v.Status == 0 || v.Status == 1))
                Cpu = Math.Min(100, v.Double);   // Utility는 터보 때 100을 넘는다 (작업 관리자도 100에서 자른다)
        }
        Static();
    }

    // 메모리와 고정·이동식 드라이브 용량 (네트워크 드라이브는 느릴 수 있어 뺀다)
    void Static()
    {
        try { var m = new MemStatus(); if (GlobalMemoryStatusEx(m)) { MemTotal = m.Total; MemUsed = m.Total - m.Avail; } } catch { }
        var list = new List<Disk>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if ((d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) || !d.IsReady || d.TotalSize <= 0) continue;
                    list.Add(new Disk { Name = d.Name.TrimEnd('\\'), Free = d.AvailableFreeSpace, Total = d.TotalSize });
                }
                catch { }   // 꺼내는 중인 USB 등
            }
        }
        catch { }
        Disks = list;
    }
}

class Flyout : Form
{
    readonly Svc[] svcs;
    public DateTime HiddenAt;
    readonly Font title = new Font("Segoe UI Semibold", 10.5f), body = new Font("Segoe UI", 9f), small = new Font("Segoe UI", 8f);
    readonly Font icon = new Font("Segoe MDL2 Assets", 9f);   // Windows 10/11 기본 아이콘 글꼴
    readonly float k;   // DPI 배율. 글꼴(pt)은 알아서 커지지만 간격은 직접 맞춘다
    bool fromBottom, overRefresh, overMore;
    Rectangle refreshRect;
    public bool Busy;
    public Action RefreshClicked;
    public readonly SysMon Sys = new SysMon();
    bool compact;   // 화면이 낮아 다 안 들어가면 "이 PC" 섹션의 설명 줄을 뺀다
    bool showPc = true;

    // "이 PC" 섹션 켬/끔. 끄면 재지도 않는다
    public bool ShowPc
    {
        get { return showPc; }
        set
        {
            showPc = value;
            if (!Visible) return;
            if (value) Sys.Start(); else Sys.Stop();
            Refit();
        }
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);

    public Flyout(Svc[] s)
    {
        svcs = s;
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
        StartPosition = FormStartPosition.Manual; DoubleBuffered = true;
        using (var g = CreateGraphics()) k = g.DpiX / 96f;
        Width = S(340);
        Deactivate += delegate { Hide(); HiddenAt = DateTime.Now; App.Trim(); };
        KeyPreview = true; KeyDown += (o, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
        var tick = new System.Windows.Forms.Timer { Interval = 1000 };   // 열려 있는 동안 "N초 전"과 PC 상태를 1초마다 맞춘다
        tick.Tick += delegate { if (showPc) Sys.Sample(); Invalidate(); };
        // 백그라운드 측정이 끝나면 바로 다시 그린다 (다음 1초를 기다리지 않게). USB를 꽂거나 빼면 디스크 칸 수가 바뀌니 높이도 맞춘다
        Sys.Changed = delegate { try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)delegate { if (Visible) Refit(); }); } catch { } };
        // 높이는 뜨기 전에 재는데 그땐 디스크 목록이 비어 있다: 측정을 시작한 뒤(디스크는 바로 읽힌다) 높이를 다시 맞춘다
        VisibleChanged += delegate { tick.Enabled = Visible; if (Visible && showPc) { Sys.Start(); Refit(); } else Sys.Stop(); };
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        bool over = refreshRect.Contains(e.Location), more = moreRect.Contains(e.Location);
        if (over != overRefresh || more != overMore) { overRefresh = over; overMore = more; Cursor = over || more ? Cursors.Hand : Cursors.Default; Invalidate(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (overRefresh || overMore) { overRefresh = overMore = false; Cursor = Cursors.Default; Invalidate(); }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && refreshRect.Contains(e.Location) && RefreshClicked != null) RefreshClicked();
        else if (e.Button == MouseButtons.Left && moreRect.Contains(e.Location)) { DisksOpen = !DisksOpen; Refit(); }   // 디스크 더보기 / 접기
        base.OnMouseClick(e);
    }

    int S(float v) { return (int)Math.Round(v * k); }

    protected override CreateParams CreateParams
    {
        get { var p = base.CreateParams; p.ClassStyle |= 0x20000; /* CS_DROPSHADOW */ return p; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4);   // DWMWA_WINDOW_CORNER_PREFERENCE
    }

    // 작업 영역 높이에 맞춰 줄일지 정하고 높이를 잰다
    int Fit(Rectangle wa)
    {
        compact = false;
        int h = Arrange(null);
        if (h > wa.Height - S(24)) { compact = true; h = Arrange(null); }
        return h;
    }

    public void ShowNear()
    {
        var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        Height = Fit(wa);
        Left = Math.Max(wa.Left + S(12), Math.Min(Cursor.Position.X - Width / 2, wa.Right - Width - S(12)));
        fromBottom = Cursor.Position.Y > wa.Top + wa.Height / 2;
        Top = fromBottom ? wa.Bottom - Height - S(12) : wa.Top + S(12);
        BackColor = Theme.Light ? Color.FromArgb(243, 243, 243) : Color.FromArgb(32, 32, 32);
        Invalidate(); Show(); Activate();
    }

    // 열려 있는 동안 내용이 바뀌면 작업 표시줄 쪽 가장자리를 기준으로 높이만 맞춘다
    public void Refit()
    {
        int h = Fit(Screen.FromControl(this).WorkingArea);
        if (h != Height) { int bottom = Bottom; Height = h; if (fromBottom) Top = bottom - h; }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;   // 막대 가장자리를 픽셀에 딱 맞춘다
        e.Graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        Arrange(e.Graphics);
    }

    // 그리기와 높이 계산을 한 곳에서 한다 (g가 null이면 높이만 잰다)
    int Arrange(Graphics g)
    {
        var fg = Theme.Fg; var sub = Color.FromArgb(150, fg); var track = Color.FromArgb(Theme.Light ? 40 : 60, fg);
        int x = S(18), w = Width - x * 2, y = S(16);
        DateTime updated = DateTime.MinValue, checkedAt = DateTime.MinValue;
        int shown = 0;
        foreach (var s in svcs)
        {
            if (s.Checked > checkedAt) checkedAt = s.Checked;
            if (!s.Shown) continue;   // 로그인하지 않은 서비스는 우클릭 메뉴에서만 안내한다
            shown++;
            if (g != null)
            {
                using (var b = new SolidBrush(s.Brand)) g.FillEllipse(b, x, y + (title.Height - S(8)) / 2, S(8), S(8));
                TextRenderer.DrawText(g, s.Name, title, new Point(x + S(14), y), fg);
            }
            y += title.Height + S(14);
            var msg = Theme.Message(s);
            if (msg != null)
            {
                int eh = TextRenderer.MeasureText(msg, small, new Size(w, int.MaxValue), TextFormatFlags.WordBreak).Height;
                if (g != null) TextRenderer.DrawText(g, msg, small, new Rectangle(x, y, w, eh), sub, TextFormatFlags.WordBreak);
                y += eh + S(12);
            }
            foreach (var win in s.Wins)   // 일시적 오류면 마지막 값도 흐리게 함께 보여 준다
            {
                double p = win.Now;
                if (g != null)
                {
                    TextRenderer.DrawText(g, win.Label, body, new Point(x, y), fg);
                    TextRenderer.DrawText(g, p < 0 ? "–" : Math.Round(p) + L.T("% 사용", "% used"), body, new Rectangle(x, y, w, body.Height), fg, TextFormatFlags.Right);
                    Bar(g, x, y + body.Height + S(4), w, S(4), p, Theme.Dim(p >= 80 ? Theme.Warn : s.Brand, s.Error != null), track);
                    TextRenderer.DrawText(g, ResetText(win.Reset), small, new Point(x, y + body.Height + S(12)), sub);
                }
                y += body.Height + S(12) + small.Height + S(10);
            }
            if (s.Updated > updated) updated = s.Updated;
            y += S(6);
        }
        if (shown == 0)   // 둘 다 로그인 정보가 없을 때
        {
            string hint = L.T("Claude나 Codex에 로그인하면\n여기에 사용량이 나옵니다.\n우클릭해서 로그인하거나 설치할 수 있어요.",
                "Sign in to Claude Code or Codex\nand your usage shows up here.\nRight-click to sign in or install.");
            int hh = TextRenderer.MeasureText(hint, body, new Size(w, int.MaxValue), TextFormatFlags.WordBreak).Height;
            if (g != null) TextRenderer.DrawText(g, hint, body, new Rectangle(x, y, w, hh), fg, TextFormatFlags.WordBreak);
            y += hh + S(14);
        }
        if (showPc) y = PcSection(g, x, w, y, fg, sub, track);
        // 맨 아래: 언제 갱신했는지 · 갱신 주기 · 새로고침 버튼
        int bh = Math.Max(small.Height, S(26));
        refreshRect = new Rectangle(x + w - S(26), y, S(26), bh);
        if (g != null)
        {
            string info = Busy ? L.T("갱신 중…", "Refreshing…")
                : updated != DateTime.MinValue ? L.T("마지막 갱신 ", "Updated ") + Ago(DateTime.Now - updated)
                : checkedAt != DateTime.MinValue ? L.T("마지막 확인 ", "Checked ") + Ago(DateTime.Now - checkedAt)
                : L.T("갱신 중…", "Refreshing…");
            info += L.T(" · " + App.RefreshMinutes + "분마다", " · every " + App.RefreshMinutes + " min");
            TextRenderer.DrawText(g, info, small, new Rectangle(x, y, w - S(30), bh), sub, TextFormatFlags.VerticalCenter);
            if (overRefresh) using (var hb = new SolidBrush(Color.FromArgb(Theme.Light ? 18 : 28, fg))) g.FillRectangle(hb, refreshRect);
            TextRenderer.DrawText(g, "", icon, refreshRect, Busy ? sub : fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        return y + bh + S(12);
    }

    // "이 PC": CPU·메모리를 한 줄에 반씩, 그 아래 디스크별 남은 용량을 한 줄 4칸 그리드로.
    // 두 줄(5개) 이상이면 첫 줄만 보이고 "더보기"로 편다. CPU는 모르면 "–" (연 뒤 첫 1초)
    const int DiskCols = 4;
    public bool DisksOpen;   // 더보기로 펼쳤는지 (창을 닫아도 기억한다)
    Rectangle moreRect;

    int PcSection(Graphics g, int x, int w, int y, Color fg, Color sub, Color track)
    {
        var m = Sys; bool light = Theme.Light;
        Color blue = light ? Color.FromArgb(37, 99, 235) : Color.FromArgb(96, 165, 250);
        if (g != null)
        {
            using (var b = new SolidBrush(blue)) g.FillEllipse(b, x, y + (title.Height - S(8)) / 2, S(8), S(8));
            TextRenderer.DrawText(g, L.T("이 PC", "This PC"), title, new Point(x + S(14), y), fg);
            TextRenderer.DrawText(g, L.T("1초마다", "every 1 s"), small, new Rectangle(x, y, w, title.Height), sub, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        }
        y += title.Height + S(14);

        // CPU | 메모리 (2×1)
        int gap = S(14), half = (w - gap) / 2;
        double memPct = m.MemTotal > 0 ? m.MemUsed / m.MemTotal * 100 : -1;
        int h1 = Tile(g, x, y, half, "CPU", m.Cpu < 0 ? "–" : Math.Round(m.Cpu) + "%", m.Cpu, blue,
            L.T("논리 프로세서 " + Environment.ProcessorCount + "개", Environment.ProcessorCount + " logical CPUs"), fg, sub, track);
        Tile(g, x + half + gap, y, half, L.T("메모리", "Memory"), m.MemTotal > 0 ? Gb(m.MemUsed) + " / " + Gb(m.MemTotal) + " GB" : "–", memPct, blue,
            m.MemTotal > 0 ? L.T(Math.Round(memPct) + "% · " + Gb(m.MemTotal - m.MemUsed) + " GB 여유", Math.Round(memPct) + "% · " + Gb(m.MemTotal - m.MemUsed) + " GB free") : "", fg, sub, track);
        y += h1 + S(4);

        // 디스크: 남은 용량 (막대는 탐색기처럼 쓴 만큼 채우고, 90% 넘게 차면 빨간색)
        var disks = m.Disks;
        int rows = (disks.Count + DiskCols - 1) / DiskCols, shownRows = rows >= 2 && !DisksOpen ? 1 : rows;
        moreRect = Rectangle.Empty;
        if (disks.Count > 0)
        {
            if (g != null) TextRenderer.DrawText(g, L.T("디스크 · 남은 용량", "Disks · free space"), small, new Point(x, y), sub);
            if (rows >= 2)
            {
                string more = DisksOpen ? L.T("접기 ▴", "Less ▴") : L.T("더보기 (+" + (disks.Count - DiskCols) + ") ▾", "More (+" + (disks.Count - DiskCols) + ") ▾");
                var sz = TextRenderer.MeasureText(more, small);
                moreRect = new Rectangle(x + w - sz.Width - S(4), y - S(3), sz.Width + S(4), small.Height + S(6));
                if (g != null)
                {
                    if (overMore) using (var hb = new SolidBrush(Color.FromArgb(light ? 18 : 28, fg))) g.FillRectangle(hb, moreRect);
                    TextRenderer.DrawText(g, more, small, moreRect, blue, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
            }
            y += small.Height + S(8);
            int dgap = S(10), cw = (w - dgap * (DiskCols - 1)) / DiskCols, th = 0;
            for (int i = 0; i < Math.Min(disks.Count, shownRows * DiskCols); i++)
            {
                var d = disks[i];
                int col = i % DiskCols, row = i / DiskCols;
                if (col == 0 && row > 0) y += th + S(2);
                double used = (d.Total - d.Free) / d.Total * 100;
                // 칸이 좁아 남은 용량은 칸 폭을 다 쓰는 아래 줄에 쓰고, 위에는 사용률. 설명 줄을 뺀 낮은 화면이면 위에 남은 용량
                string free = DiskSize(d.Free);
                th = Tile(g, x + col * (cw + dgap), y, cw, d.Name, compact ? free : Math.Round(used) + "%", used, blue,
                    DiskNote(d, cw), fg, sub, track, 90);
            }
            y += th;
        }
        return y + S(6);
    }

    // 이름·값 / 막대 / 설명 줄(좁은 화면이면 생략). 높이를 돌려준다. warn% 이상이면 빨간 막대
    int Tile(Graphics g, int x, int y, int w, string label, string right, double p, Color fill, string note, Color fg, Color sub, Color track, double warn = 80)
    {
        if (g != null)
        {
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            TextRenderer.DrawText(g, label, body, new Point(x, y), fg, flags);
            TextRenderer.DrawText(g, right, body, new Rectangle(x, y, w, body.Height), fg, flags | TextFormatFlags.Right | TextFormatFlags.Bottom);
            Bar(g, x, y + body.Height + S(4), w, S(4), p, p >= warn ? Theme.Warn : fill, track);
            if (!compact) TextRenderer.DrawText(g, note, small, new Rectangle(x, y + body.Height + S(12), w, small.Height), sub, flags | TextFormatFlags.EndEllipsis);
        }
        return body.Height + S(12) + (compact ? 0 : small.Height) + S(10);
    }

    static string Gb(double bytes) { return (bytes / 1073741824).ToString("0.0", CultureInfo.CurrentCulture); }
    // 디스크 칸 아래 줄: "남은 / 전체 GB" (단위가 다르면 "812 GB / 1.8 TB"), 칸에 안 들어가면 "남은 GB 남음"
    string DiskNote(SysMon.Disk d, int cw)
    {
        string fu, tu, f = DiskSize(d.Free, out fu), t = DiskSize(d.Total, out tu);
        string both = fu == tu ? f + " / " + t + " " + tu : f + " " + fu + " / " + t + " " + tu;
        return TextRenderer.MeasureText(both, small, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width <= cw
            ? both : L.T(f + " " + fu + " 남음", f + " " + fu + " free");
    }
    static string DiskSize(double bytes) { string u, n = DiskSize(bytes, out u); return n + " " + u; }
    // 디스크 크기: 1000 GB 이상은 TB로 (좁은 칸에 맞게)
    static string DiskSize(double bytes, out string unit)
    {
        double gb = bytes / 1073741824;
        if (gb >= 1000) { unit = "TB"; return (gb / 1024).ToString("0.0", CultureInfo.CurrentCulture); }
        unit = "GB"; return gb.ToString(gb < 10 ? "0.0" : "0", CultureInfo.CurrentCulture);
    }

    static void Bar(Graphics g, int x, int y, int w, int h, double p, Color fill, Color track)
    {
        using (var t = new SolidBrush(track)) g.FillRectangle(t, x, y, w, h);
        if (p > 0) using (var f = new SolidBrush(fill)) g.FillRectangle(f, x, y, (int)(w * Math.Min(p, 100) / 100), h);
    }

    static string ResetText(DateTimeOffset? r)
    {
        if (!r.HasValue) return "";
        var left = r.Value - DateTimeOffset.Now;
        if (left.Ticks < 0) return L.T("리셋됨", "Reset");
        // Windows 지역 설정의 표준 표기를 따른다. 오늘이면 시간만, 아니면 날짜·요일까지
        // (예: 10월 26일 (월) 오후 3:20 / Mon, October 26 3:20 PM / 26. Oktober (Mo) 15:20)
        var c = CultureInfo.CurrentCulture; var f = c.DateTimeFormat;
        string when = r.Value.Date == DateTimeOffset.Now.Date ? r.Value.ToString(f.ShortTimePattern)
            : c.TwoLetterISOLanguageName == "en" ? r.Value.ToString("ddd, " + f.MonthDayPattern + " " + f.ShortTimePattern)
            : r.Value.ToString(f.MonthDayPattern + " (ddd) " + f.ShortTimePattern);
        return L.T("리셋 " + when + " · " + Dur(left) + " 후", "Resets " + when + " · in " + Dur(left));
    }

    static string Dur(TimeSpan t)
    {
        if (t.TotalDays >= 1) return L.T((int)t.TotalDays + "일 " + t.Hours + "시간", (int)t.TotalDays + "d " + t.Hours + "h");
        if (t.TotalHours >= 1) return L.T((int)t.TotalHours + "시간 " + t.Minutes + "분", (int)t.TotalHours + "h " + t.Minutes + "m");
        return Math.Max(1, t.Minutes) + L.T("분", "m");
    }

    static string Ago(TimeSpan t)
    {
        if (t.TotalSeconds < 60) return Math.Max(0, (int)t.TotalSeconds) + L.T("초 전", "s ago");
        if (t.TotalMinutes < 60) return (int)t.TotalMinutes + L.T("분 전", "m ago");
        return (int)t.TotalHours + L.T("시간 전", "h ago");
    }
}

class About : Form
{
    public About()
    {
        Text = L.T("정보", "About"); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(640, 260); ShowInTaskbar = false;
        KeyPreview = true; KeyDown += (o, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("banner.png");
        if (st != null) Controls.Add(new PictureBox { Image = Image.FromStream(st), SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(0, 0, 640, 200) });
        var link = new LinkLabel { Text = "v" + App.Version.ToString(3) + "  ·  github.com/" + App.Repo, AutoSize = true, Location = new Point(16, 222) };
        link.LinkClicked += delegate { App.Open("https://github.com/" + App.Repo); };
        Controls.Add(link);
    }
}

// 알림 영역 바로 왼쪽에 붙는 투명 창. 로그인된 서비스마다 숫자 2줄(5시간/주간) + 게이지.
// Windows 11에는 deskband가 없어서 topmost 창을 작업 표시줄 바로 위 z-order에 계속 끼워 둔다.
// (작업 표시줄을 owner로 삼으면 탐색기와 입력이 묶여, 이 앱이 멈출 때 작업 표시줄까지 멈춘다)
class TaskbarWidget : Form
{
    public readonly IntPtr Taskbar;
    readonly Svc[] svcs;
    Rectangle bounds;
    bool hover;

    struct RECT { public int L, T, R, B; }
    struct POINT { public int X, Y; }
    struct SIZE { public int W, H; }
    struct BLENDFUNCTION { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll")] static extern IntPtr FindWindow(string c, string n);
    [DllImport("user32.dll")] static extern IntPtr FindWindowEx(IntPtr p, IntPtr after, string c, string n);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, int flags);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT pt, ref SIZE sz, IntPtr src, ref POINT srcPt, int key, ref BLENDFUNCTION bf, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);

    public static IntPtr FindTaskbar() { return FindWindow("Shell_TrayWnd", null); }

    public TaskbarWidget(IntPtr taskbar, Svc[] s)
    {
        Taskbar = taskbar; svcs = s;
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
        MouseEnter += delegate { hover = true; Redraw(); };
        MouseLeave += delegate { hover = false; Redraw(); };
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get { var p = base.CreateParams; p.ExStyle |= 0x80000 | 0x80 | 0x8 | 0x8000000; return p; }   // LAYERED | TOOLWINDOW | TOPMOST | NOACTIVATE
    }

    // 0.25초마다(그리고 데이터가 바뀔 때): 작업 표시줄과 알림 영역 위치·보여 줄 서비스 수를 따라간다
    public void Follow(bool redraw)
    {
        RECT tb, tray;
        var notify = FindWindowEx(Taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (!GetWindowRect(Taskbar, out tb) || notify == IntPtr.Zero || !GetWindowRect(notify, out tray) || tb.B - tb.T > tb.R - tb.L)
        { Hide(); return; }   // ponytail: 세로 작업 표시줄(Windows 10)은 숨김. 필요하면 알림 영역 위쪽 배치 추가
        int h = tb.B - tb.T, width = WidgetWidth(Em(h), Blocks().Count);
        var r = new Rectangle(tray.L - width, tb.T, width, h);
        if (!Visible) Show();
        FixZ();
        if (redraw || r != bounds) { bounds = r; Redraw(); }
    }

    // 작업 표시줄 바로 위에만 둔다: 작업 표시줄이 앞으로 오면 따라 올라가고, 그 위에 뜨는 메뉴는 가리지 않는다
    public void FixZ()
    {
        if (!IsHandleCreated) return;
        var above = GetWindow(Taskbar, 3);   // GW_HWNDPREV
        if (above != Handle) SetWindowPos(Handle, above == IntPtr.Zero ? (IntPtr)(-1) : above, 0, 0, 0, 0, 0x13);   // NOSIZE | NOMOVE | NOACTIVATE
    }

    // 로그인된 서비스만 칸을 만든다. 하나도 없으면 빈 칸 하나(클릭하면 안내)
    List<Svc> Blocks()
    {
        var l = new List<Svc>();
        foreach (var s in svcs) if (s.Shown) l.Add(s);
        if (l.Count == 0) l.Add(null);
        return l;
    }

    // 작업 표시줄 48px일 때 숫자 약 11.7px (8.75pt)
    static float Em(int h) { return h * 35f / 144f; }
    static int R(double v) { return (int)Math.Round(v); }
    // 폭을 줄여 둔 이유: Windows 11 작업 표시줄 버튼은 알림 영역 왼쪽 약 58px(48px 높이 기준)까지만 비워 둬서, 그보다 넓으면 마지막 버튼과 겹친다
    static int Pad(float em) { return R(em * 0.25); }
    static int BlockW(float em) { return R(em * 1.9); }
    static int Gap(float em) { return R(em * 0.5); }
    static int WidgetWidth(float em, int blocks) { return Pad(em) * 2 + BlockW(em) * blocks + Gap(em) * (blocks - 1); }

    public void Redraw()
    {
        if (bounds.Width == 0 || !IsHandleCreated) return;
        using (var bmp = Draw(bounds.Size)) Push(bmp, bounds.Location);
    }

    Bitmap Draw(Size sz)
    {
        float em = Em(sz.Height);
        int bw = BlockW(em), gap = Gap(em), pad = Pad(em);
        float fontPx = em - sz.Height / 48f;   // 글자는 1px(48px 기준) 작게
        int bar = Math.Max(3, R(sz.Height / 24.0) + 1), digit = R(fontPx * 0.7);   // 막대는 1px 두껍게. Segoe UI 숫자 높이 ≈ 0.7em
        int rowH = digit + Math.Max(2, R(em / 5)) + bar, rowGap = Math.Max(3, R(em * 0.35));
        int top = (sz.Height - rowH * 2 - rowGap) / 2, inset = Math.Max(2, sz.Height / 12);
        var fg = Theme.Fg;
        var bmp = new Bitmap(sz.Width, sz.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        using (var font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var text = new SolidBrush(fg))
        using (var track = new SolidBrush(Color.FromArgb(Theme.Light ? 50 : 70, fg)))
        using (var bg = new SolidBrush(Color.FromArgb(hover ? (Theme.Light ? 16 : 22) : 1, fg)))   // 알파 0인 픽셀은 클릭이 통과하므로 최소 1
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;   // 막대 가장자리를 픽셀에 딱 맞춘다
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using (var path = Round(new Rectangle(0, inset, sz.Width, sz.Height - inset * 2), inset)) g.FillPath(bg, path);
            float ascent = font.FontFamily.GetCellAscent(font.Style) * fontPx / font.FontFamily.GetEmHeight(font.Style);
            var fmt = StringFormat.GenericTypographic;
            var blocks = Blocks();
            for (int c = 0; c < blocks.Count; c++)
            {
                var s = blocks[c];
                int x = pad + c * (bw + gap);
                var rows = s == null ? new Win[2] : new[] { s.Short, s.Week };
                bool dim = s == null || s.Error != null;   // 빈 칸이거나 오류 중이면 흐리게
                text.Color = Theme.Dim(fg, dim);
                for (int i = 0; i < 2; i++)
                {
                    var w = rows[i];
                    double p = w == null ? -1 : w.Now;
                    string t = p < 0 ? "-" : Math.Round(p).ToString();
                    int y = top + i * (rowH + rowGap);
                    float tw = g.MeasureString(t, font, PointF.Empty, fmt).Width;
                    g.DrawString(t, font, text, (float)Math.Round(x + (bw - tw) / 2), y + digit - ascent, fmt);   // 숫자 아래선을 y+digit에 맞춘다
                    int by = y + rowH - bar;
                    g.FillRectangle(track, x, by, bw, bar);
                    if (p > 0) using (var fill = new SolidBrush(Theme.Dim(p >= 80 ? Theme.Warn : s.Brand, dim)))
                        g.FillRectangle(fill, x, by, Math.Max(1, R(bw * Math.Min(p, 100) / 100)), bar);
                }
            }
        }
        return bmp;
    }

    static GraphicsPath Round(Rectangle r, int rad)
    {
        var p = new GraphicsPath(); int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    // 반투명 비트맵을 그대로 화면에 올린다 (per-pixel alpha)
    void Push(Bitmap bmp, Point at)
    {
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hb = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hb);
        var dst = new POINT { X = at.X, Y = at.Y }; var src = new POINT(); var size = new SIZE { W = bmp.Width, H = bmp.Height };
        var blend = new BLENDFUNCTION { Alpha = 255, Format = 1 };   // AC_SRC_ALPHA
        UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2);   // ULW_ALPHA
        SelectObject(mem, old); DeleteObject(hb); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
    }
}

class App : ApplicationContext
{
    public const string Repo = "haengseon/ClaudeCodexUsageWinTray";
    public static readonly Version Version = Assembly.GetExecutingAssembly().GetName().Version;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "ClaudeCodexUsageWinTray";
    const string SettingsKey = @"Software\ClaudeCodexUsageWinTray";
    static readonly int[] Intervals = { 1, 2, 5, 10, 15, 30, 60 };   // 비슷한 앱들(CodexBar 등)도 1~30분, 기본 5분

    // 로그인 방법: CLI가 있으면 CLI, 없으면 데스크톱 앱(claude:// · codex:// · chatgpt://), 그것도 없으면 내려받기 페이지
    readonly Svc claude = new Svc { Name = "Claude", Brand = Color.FromArgb(217, 119, 87), Cli = "claude", LoginArgs = "auth login",
        AppScheme = "claude", Download = "https://claude.com/download" };
    readonly Svc codex = new Svc { Name = "Codex", Brand = Color.FromArgb(16, 163, 127), Cli = "codex", LoginArgs = "login",
        AppScheme = "codex", AltScheme = "chatgpt", Download = "https://developers.openai.com/codex" };
    readonly Svc[] svcs;
    readonly Flyout flyout;
    ContextMenuStrip menu;
    TaskbarWidget widget;
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer(), dock = new System.Windows.Forms.Timer(), loginWatch = new System.Windows.Forms.Timer();
    readonly SynchronizationContext ui;
    DateTime lastUpdateCheck = DateTime.MinValue, loginUntil;
    Release available;   // 찾았지만 아직 설치하지 않은 새 버전 (수동 업데이트일 때)
    DateTime[] loginStamps;
    int busy;
    FileSystemWatcher watch;
    DateTime shownSnap;

    delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr p, IntPtr min, IntPtr max);

    // 대부분 가만히 있는 앱이라, 한 번 쓰고 끝난 런타임·화면 코드가 RAM에 남지 않게 Windows에 돌려준다 (필요하면 다시 올라온다)
    public static void Trim() { SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1)); }
    readonly WinEventProc onForeground;   // 콜백이 GC되지 않게 붙잡아 둔다

    public App()
    {
        ui = new WindowsFormsSynchronizationContext();
        svcs = new[] { claude, codex };
        // 네트워크 전에 로그인 정보가 있는지만 먼저 봐서 처음부터 알맞은 칸 수로 그린다
        claude.State = Api.HasLogin(Api.ClaudeCred, "claudeAiOauth") ? State.Checking : State.Login;
        codex.State = Api.HasLogin(Api.CodexAuth, "tokens") ? State.Checking : State.Login;
        flyout = new Flyout(svcs) { ShowPc = ShowPc };
        flyout.RefreshClicked = () => Refresh(true);
        timer.Interval = RefreshMinutes * 60000; timer.Tick += delegate { Refresh(); }; timer.Start();
        dock.Interval = 250; dock.Tick += delegate { Dock(false); }; dock.Start();
        loginWatch.Interval = 3000; loginWatch.Tick += delegate { WatchLogin(); };
        // 작업 표시줄이 앞으로 나오면(클릭 등) 바로 위젯을 다시 그 위에 끼운다
        onForeground = delegate { try { if (widget != null) widget.FixZ(); } catch { } };   // 네이티브 콜백이라 예외가 새면 앱이 죽는다
        SetWinEventHook(3, 3, IntPtr.Zero, onForeground, 0, 0, 0);   // EVENT_SYSTEM_FOREGROUND, WINEVENT_OUTOFCONTEXT
        SystemEvents.UserPreferenceChanged += delegate { Redraw(); };
        Watch();
        Dock(false);
        Refresh();
    }

    // 탐색기가 재시작되면 작업 표시줄 창이 바뀌므로 위젯을 새로 만든다
    void Dock(bool redraw)
    {
        var tb = TaskbarWidget.FindTaskbar();
        if (widget != null && (widget.IsDisposed || widget.Taskbar != tb)) { widget.Dispose(); widget = null; }
        if (widget == null && tb != IntPtr.Zero)
        {
            widget = new TaskbarWidget(tb, svcs);
            widget.MouseUp += (o, e) =>
            {
                if (e.Button == MouseButtons.Right) ShowMenu();
                else if (flyout.Visible) flyout.Hide();
                else if ((DateTime.Now - flyout.HiddenAt).TotalMilliseconds > 400) flyout.ShowNear();
            };
        }
        if (widget != null) widget.Follow(redraw);
    }

    // statusLine이 사용량 파일을 바꾸면 네트워크 없이 바로 반영한다
    void Watch()
    {
        if (watch != null || !Directory.Exists(StatusLine.Folder)) return;
        try
        {
            watch = new FileSystemWatcher(StatusLine.Folder, Path.GetFileName(StatusLine.DataFile));
            watch.Changed += delegate { ui.Post(delegate { FromStatusLine(); }, null); };
            watch.Created += delegate { ui.Post(delegate { FromStatusLine(); }, null); };
            watch.Renamed += delegate { ui.Post(delegate { FromStatusLine(); }, null); };   // 임시 파일을 바꿔치기하며 쓴다
            watch.Error += delegate { ui.Post(delegate { if (watch != null) { watch.Dispose(); watch = null; } }, null); };   // 폴더가 지워지면 멈춘다: 다음 갱신 때 다시 붙인다
            watch.EnableRaisingEvents = true;
        }
        catch { watch = null; }
    }

    void FromStatusLine()
    {
        var snap = StatusLine.Read();
        if (snap == null || snap.At <= shownSnap) return;
        shownSnap = snap.At;
        StatusLine.Apply(claude, snap);
        Redraw();
    }

    void Redraw()
    {
        Dock(true);
        if (flyout.Visible) flyout.Refit();
    }

    void ShowMenu()
    {
        if (menu != null) menu.Dispose();
        menu = new ContextMenuStrip();
        foreach (var s in svcs) menu.Items.Add(AuthItem(s));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(L.T("새로고침", "Refresh"), null, delegate { Refresh(true); });
        var every = new ToolStripMenuItem(L.T("갱신 간격", "Refresh interval"));
        int current = RefreshMinutes;
        foreach (var m in Intervals)
        {
            int min = m;
            every.DropDownItems.Add(new ToolStripMenuItem(min + L.T("분", " min") + (min == 5 ? L.T(" (기본)", " (default)") : ""), null,
                delegate { RefreshMinutes = min; timer.Interval = min * 60000; }) { Checked = min == current });
        }
        menu.Items.Add(every);
        bool linked = StatusLine.Linked;
        menu.Items.Add(new ToolStripMenuItem(L.T("Claude Code 상태 줄에서 받기", "Read from Claude Code status line"), null, delegate { Link(!linked); }) { Checked = linked });
        menu.Items.Add(new ToolStripMenuItem(L.T("창에 PC 상태 보기", "Show PC stats in panel"), null, delegate { ShowPc = !flyout.ShowPc; flyout.ShowPc = ShowPc; }) { Checked = flyout.ShowPc });
        menu.Items.Add(new ToolStripMenuItem(L.T("Windows 시작 시 자동 실행", "Start with Windows"), null, delegate { AutoStart = !AutoStart; }) { Checked = AutoStart });
        var update = new ToolStripMenuItem(available != null ? L.T("업데이트 (새 버전 있음)", "Update (new version)") : L.T("업데이트", "Update"));
        update.DropDownItems.Add(new ToolStripMenuItem(L.T("자동 업데이트", "Update automatically"), null, delegate { AutoUpdate = !AutoUpdate; }) { Checked = AutoUpdate });
        update.DropDownItems.Add(available != null
            ? new ToolStripMenuItem(available.Tag + L.T(" 설치", " — install now"), null, delegate { var r = available; Task.Run(() => Install(r)); })
            : new ToolStripMenuItem(L.T("지금 확인", "Check now"), null, delegate { CheckNow(); }));
        update.DropDownItems.Add(new ToolStripMenuItem(L.T("현재 버전 v", "Current version v") + Version.ToString(3)) { Enabled = false });
        menu.Items.Add(update);
        menu.Items.Add(L.T("정보", "About"), null, delegate { using (var a = new About()) a.ShowDialog(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(L.T("종료", "Quit"), null, delegate { Application.Exit(); });
        SetForegroundWindow(widget.Handle);   // 메뉴 밖을 클릭하면 닫히도록
        menu.Show(Cursor.Position);
    }

    // Claude Code의 statusLine에 이 앱을 연결하거나 뗀다 (~/.claude/settings.json)
    void Link(bool on)
    {
        if (on && !Ask(L.T(
            "Claude Code 설정(" + StatusLine.Settings + ")의 statusLine에 이 앱을 연결합니다.\n\n" +
            "Claude Code를 쓰는 동안에는 사용량을 Claude Code에서 바로 받아 사용량 API를 거의 부르지 않습니다. " +
            "그래서 '요청이 많다' 메시지가 줄고, 숫자도 응답마다 바로 바뀝니다.\n\n" +
            "이미 쓰는 statusLine이 있으면 화면은 그대로 두고 그 앞에 끼워 넣습니다. 바꾸기 전 파일은 settings.json.ccuwt.bak으로 남겨 둡니다.\n\n연결할까요?",
            "This connects the app to the statusLine in your Claude Code settings (" + StatusLine.Settings + ").\n\n" +
            "While you use Claude Code, usage comes straight from Claude Code, so the app rarely calls the usage API. " +
            "You'll see fewer \"too many requests\" messages, and numbers update with every response.\n\n" +
            "If you already have a statusLine, it keeps showing; the app is placed in front of it. The previous file is kept as settings.json.ccuwt.bak.\n\nConnect?"), true))
            return;
        try { if (on) StatusLine.Link(); else StatusLine.Unlink(); }
        catch (Exception e) { Ask(L.T("Claude Code 설정을 바꾸지 못했습니다.\n", "Couldn't update Claude Code settings.\n") + e.Message, false); return; }
        Watch();
    }

    // 로그인돼 있으면 상태만 보여 주고(누를 수 없음), 아니면 설치된 것에 맞춰 로그인 / 다시 로그인 / 설치하기
    ToolStripItem AuthItem(Svc s)
    {
        string plan = string.IsNullOrEmpty(s.Plan) ? "" : " (" + char.ToUpper(s.Plan[0]) + s.Plan.Substring(1) + ")";
        string via = s.How == Setup.App ? L.T(" (앱에서)", " (in the app)") : "";
        string text; bool action = true;
        switch (s.State)
        {
            case State.Ok: text = s.Name + L.T(" 로그인됨", " signed in") + plan; action = false; break;
            case State.Limited: text = s.Name + plan + L.T(" · 요청 제한, " + Theme.Left(s) + "분 뒤 다시 확인", " · rate limited, retrying in " + Theme.Left(s) + " min"); action = false; break;
            case State.Checking: text = s.Name + L.T(" 확인 중…", " checking…"); action = false; break;
            case State.Login:
                text = s.How == Setup.None ? s.Name + L.T(" 설치하기…", " get the app…") : s.Name + L.T(" 로그인…", " sign in…") + via; break;
            case State.Relogin: text = s.Name + L.T(" 다시 로그인… (인증 만료)", " sign in again… (expired)") + via; break;
            default: text = s.Name + L.T(" 다시 로그인… (연결 오류)", " sign in again… (connection error)") + via; break;
        }
        var item = new ToolStripMenuItem(text, Dot(s.Brand)) { Enabled = action };
        if (action) item.Click += delegate { Login(s); };
        return item;
    }

    static Image Dot(Color c)
    {
        var b = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(b))
        using (var br = new SolidBrush(c)) { g.SmoothingMode = SmoothingMode.AntiAlias; g.FillEllipse(br, 4, 4, 8, 8); }
        return b;
    }

    // 로그인 창을 띄우고, 로그인 정보 파일이 바뀌는지 10분 동안 지켜보다가 바뀌면 바로 다시 읽는다
    void Login(Svc s)
    {
        var how = s.How; var target = s.HowTarget; var args = s.LoginArgs; var download = s.Download;
        Task.Run(() =>   // 프로그램 실행은 UI 밖에서 (느린 PATH·셸 연결 때문에 멈추지 않게)
        {
            if (how == Setup.Cli) Open("cmd.exe", "/c \"\"" + target + "\" " + args + " & pause\"");
            else Open(how == Setup.App ? target : download, null);
        });
        loginStamps = Stamps(); loginUntil = DateTime.Now.AddMinutes(10); loginWatch.Start();
    }

    void WatchLogin()
    {
        if (DateTime.Now > loginUntil) { loginWatch.Stop(); return; }
        var now = Stamps();
        for (int i = 0; i < now.Length; i++)
            if (now[i] != loginStamps[i]) { loginStamps = now; Refresh(true); return; }
    }

    static DateTime[] Stamps()
    {
        return new[] { File.GetLastWriteTimeUtc(Api.ClaudeCred), File.GetLastWriteTimeUtc(Api.CodexAuth) };   // 파일이 없으면 고정값
    }

    public static void Open(string file, string args = null)
    {
        try { Process.Start(new ProcessStartInfo(file, args ?? "") { UseShellExecute = true }); } catch { }
    }

    // 이 PC에서 로그인할 방법 찾기 (갱신 스레드에서 호출)
    static void Detect(Svc s)
    {
        var cli = Which(s.Cli);
        if (cli != null) { s.How = Setup.Cli; s.HowTarget = cli; return; }
        foreach (var scheme in new[] { s.AppScheme, s.AltScheme })
            if (scheme != null) using (var k = Registry.ClassesRoot.OpenSubKey(scheme))
                if (k != null && k.GetValue("URL Protocol") != null) { s.How = Setup.App; s.HowTarget = scheme + "://"; return; }
        s.How = Setup.None; s.HowTarget = null;
    }

    // PATH에서 실행 파일 찾기 (npm 설치는 .cmd, 네이티브 설치는 .exe)
    static string Which(string name)
    {
        var exts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';');
        foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            var dir = raw.Trim().Trim('"');
            if (dir.Length == 0 || !Path.IsPathRooted(dir)) continue;
            foreach (var ext in exts)
            {
                if (ext.Length == 0) continue;
                try { var f = Path.Combine(dir, name + ext); if (File.Exists(f)) return f; }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    // 갱신 간격(분, 1~60). 바꿨을 때만 레지스트리에 남긴다 — 파일은 만들지 않는다
    public static int RefreshMinutes
    {
        get
        {
            using (var k = Registry.CurrentUser.OpenSubKey(SettingsKey))
            {
                var v = k == null ? null : k.GetValue("RefreshMinutes") as int?;
                return v.HasValue && v.Value >= 1 && v.Value <= 60 ? v.Value : 5;
            }
        }
        set { using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey)) k.SetValue("RefreshMinutes", value, RegistryValueKind.DWord); }
    }

    // 자동 업데이트 켬/끔 (기본 켬). 끄면 하루 한 번 확인만 하고 설치는 메뉴에서 직접 한다
    // 클릭하면 뜨는 창의 "이 PC" 섹션 켬/끔 (기본 켬). 바꿨을 때만 레지스트리에 남긴다
    static bool ShowPc
    {
        get { using (var k = Registry.CurrentUser.OpenSubKey(SettingsKey)) return k == null || (k.GetValue("ShowPc") as int?) != 0; }
        set { using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey)) k.SetValue("ShowPc", value ? 1 : 0, RegistryValueKind.DWord); }
    }

    static bool AutoUpdate
    {
        get { using (var k = Registry.CurrentUser.OpenSubKey(SettingsKey)) return k == null || (k.GetValue("AutoUpdate") as int?) != 0; }
        set { using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey)) k.SetValue("AutoUpdate", value ? 1 : 0, RegistryValueKind.DWord); }
    }

    // 메뉴의 "지금 확인": 결과를 알려 주고, 새 버전이 있으면 설치할지 묻는다
    void CheckNow()
    {
        Task.Run(() =>
        {
            Release r = null; bool failed = false;
            try { r = Updater.Find(); } catch { failed = true; }
            lastUpdateCheck = DateTime.Now; available = r;
            ui.Post(delegate
            {
                if (failed) Ask(L.T("업데이트를 확인하지 못했습니다. 네트워크를 확인해 주세요.", "Couldn't check for updates. Please check your network."), false);
                else if (r == null) Ask(L.T("최신 버전입니다 (v", "You're up to date (v") + Version.ToString(3) + ").", false);
                else if (Ask(r.Tag + L.T(" 버전이 있습니다. 지금 설치할까요?\n설치하면 프로그램이 잠깐 다시 시작됩니다.", " is available. Install it now?\nThe app restarts briefly."), true))
                    Task.Run(() => Install(r));
            }, null);
        });
    }

    void Install(Release r)
    {
        if (!Updater.Install(r, ui))
            ui.Post(delegate { Ask(L.T("업데이트를 설치하지 못했습니다. 잠시 뒤 다시 시도해 주세요.", "Couldn't install the update. Please try again later."), false); }, null);
    }

    // 작업 표시줄 위에서 띄우는 알림창이 다른 창 뒤로 숨지 않게 맨 위 소유 창을 붙인다
    static bool Ask(string text, bool yesNo)
    {
        using (var owner = new Form { TopMost = true, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None, Size = new Size(0, 0), StartPosition = FormStartPosition.CenterScreen })
        {
            owner.Show();
            return MessageBox.Show(owner, text, "ClaudeCodexUsageWinTray", yesNo ? MessageBoxButtons.YesNo : MessageBoxButtons.OK,
                yesNo ? MessageBoxIcon.Question : MessageBoxIcon.Information) == DialogResult.Yes;
        }
    }

    static bool AutoStart
    {
        get { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(RunName) != null; }
        set
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                if (value) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\""); else k.DeleteValue(RunName, false);
        }
    }

    void Refresh(bool force = false)
    {
        if (Interlocked.Exchange(ref busy, 1) == 1) return;
        ui.Post(delegate { flyout.Busy = true; if (flyout.Visible) flyout.Invalidate(); }, null);
        Task.Run(() =>
        {
            try
            {
                foreach (var s in svcs)
                {
                    if (s == claude) FetchClaude(s, force); else Fetch(s, Api.Codex, force);
                    if (s.State != State.Ok) Detect(s);   // 로그인 메뉴가 필요할 때만 찾는다
                }
            }
            finally { busy = 0; ui.Post(delegate { flyout.Busy = false; Watch(); Redraw(); if (!flyout.Visible) Trim(); }, null); }   // 폴더가 나중에 생겨도 감시를 붙인다
            if (DateTime.Now - lastUpdateCheck > TimeSpan.FromHours(24))
            {   // 하루 한 번 확인: 자동 업데이트면 바로 설치, 아니면 메뉴에 "설치" 항목만 띄운다
                lastUpdateCheck = DateTime.Now;
                try { available = Updater.Find(); } catch { }
                if (available != null && AutoUpdate) Updater.Install(available, ui);
            }
        });
    }

    // statusLine 값이 최근이면 그걸 쓰고 API는 거의 부르지 않는다.
    // 주간 Opus/Sonnet 칸은 API에만 있어서, 그런 칸이 있는 계정만 30분마다 조용히 묻는다 (실패해도 화면에는 드러내지 않는다)
    static void FetchClaude(Svc s, bool force)
    {
        var snap = StatusLine.Read();
        if (!StatusLine.IsFresh(snap))
        {
            if (Fetch(s, Api.Claude, force)) { s.ApiAt = s.Updated; return; }
            snap = StatusLine.Read();   // 응답을 기다리는 사이 Claude Code가 새 값을 줬으면 오류 대신 그 값을 쓴다
            if (StatusLine.IsFresh(snap)) StatusLine.Apply(s, snap);
            return;
        }
        s.Checked = DateTime.Now;
        bool extras = s.ApiAt == DateTime.MinValue || s.Wins.Count > 2;
        if (extras && DateTime.Now - s.ApiAt > TimeSpan.FromMinutes(30) && DateTime.Now.AddSeconds(5) >= s.NextAt)
        {
            try { Api.Claude(s); s.ApiAt = s.Updated = DateTime.Now; s.Backoff = 0; }
            catch (WebException e)
            {
                if (Api.Status(e) == 429) { s.Backoff = Math.Min(60, Math.Max(s.Backoff, 15) * 2); s.NextAt = DateTime.Now.AddMinutes(s.Backoff); }
            }
            catch { }
        }
        Api.ClaudePlan(s);
        StatusLine.Apply(s, snap);
    }

    // 이번에 실제로 받아 왔으면 true (요청 제한으로 쉬는 중이라 건너뛰었거나 실패하면 false)
    static bool Fetch(Svc s, Action<Svc> f, bool force)
    {
        if (!force && DateTime.Now.AddSeconds(5) < s.NextAt) return false;
        s.Checked = DateTime.Now;
        try { f(s); s.Error = null; s.State = State.Ok; s.Updated = DateTime.Now; s.Backoff = 0; return true; }
        catch (AuthError e) { s.Error = e.Message; s.State = e.Missing ? State.Login : State.Relogin; s.Wins = new List<Win>(); }
        catch (Exception e)
        {
            var we = e as WebException;
            if (we != null && Api.Status(we) == 429)
            {   // 너무 자주 물으면 잠깐 막힌다: 마지막 값은 그대로 두고 간격을 두 배씩(최대 60분) 늘린다
                if (!force || s.Backoff == 0) s.Backoff = Math.Min(60, Math.Max(s.Backoff, RefreshMinutes) * 2);   // 직접 누른 새로고침은 더 늘리지 않는다
                s.NextAt = DateTime.Now.AddMinutes(s.Backoff);
                s.Error = ""; s.State = State.Limited;   // 문구는 남은 시간을 그릴 때 계산한다
                return false;
            }
            s.Error = we != null ? L.T("네트워크 오류: ", "Network error: ") + e.Message : e.Message;
            s.State = State.Error;
        }
        return false;
    }

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main(string[] args)
    {
        // Claude Code가 statusLine으로 실행한 경우: 사용량만 남기고 곧바로 끝낸다 (창·뮤텍스 없이)
        if (args.Length > 0 && args[0].StartsWith("--statusline")) { StatusLine.Run(args[0] == "--statusline-pipe"); return; }
        SetProcessDPIAware();
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; // TLS 1.3
        bool updated = Array.IndexOf(args, "--updated") >= 0;
        using (var mutex = new Mutex(false, "ClaudeCodexUsageWinTray"))
        {
            bool owned;
            try { owned = mutex.WaitOne(updated ? 15000 : 0); }
            catch (AbandonedMutexException) { owned = true; }   // 이전 실행이 놓지 않고 끝났어도 넘겨받은 것
            if (!owned) return;
            try
            {
                Updater.Cleanup();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate { };   // 화면 쪽 예외로 오류 창을 띄우지 않는다
                Application.Run(new App());
            }
            finally { mutex.ReleaseMutex(); }   // 업데이트로 새로 뜬 실행이 바로 넘겨받게
        }
    }
}

// 같은 폴더의 exe를 GitHub 최신 릴리스로 교체한다. 실행 중인 exe도 이름 변경은 가능하다.
static class Updater
{
    static string Exe { get { return Application.ExecutablePath; } }

    // 업데이트 직후엔 이전 프로세스가 아직 끝나는 중이라 .old가 잠겨 있다: 30초 동안 1초마다 다시 지운다
    public static void Cleanup()
    {
        Task.Run(() =>
        {
            for (int i = 0; i < 30; i++)
            {
                bool left = false;
                foreach (var f in new[] { Exe + ".old", Exe + ".new" })
                    try { if (File.Exists(f)) File.Delete(f); } catch { left = true; }
                if (!left) return;
                Thread.Sleep(1000);
            }
        });
    }

    // 지금보다 새 릴리스가 있으면 그 정보를, 없으면 null (네트워크 오류는 예외로 올린다)
    public static Release Find()
    {
        var json = new JavaScriptSerializer();
        var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + App.Repo + "/releases/latest");
        req.UserAgent = "ClaudeCodexUsageWinTray"; req.Accept = "application/vnd.github+json"; req.Timeout = 15000;
        string body;
        using (var res = req.GetResponse()) using (var r = new StreamReader(res.GetResponseStream())) body = r.ReadToEnd();
        var rel = (Dictionary<string, object>)json.DeserializeObject(body);
        var tag = (string)rel["tag_name"];
        if (new Version(tag.TrimStart('v', 'V')) <= App.Version) return null;   // 1.0.0 은 1.0.0.0 보다 작게 비교되어 같은 버전도 건너뛴다
        foreach (Dictionary<string, object> a in (object[])rel["assets"])
            if (((string)a["name"]).EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return new Release { Tag = tag, Url = (string)a["browser_download_url"], Size = Convert.ToInt64(a["size"]),
                    Digest = a.ContainsKey("digest") ? a["digest"] as string : null };
        return null;
    }

    // 내려받아 검사한 뒤 같은 자리에서 교체하고 새 버전을 띄운다. 실패하면 false (원래 exe는 그대로)
    public static bool Install(Release rel, SynchronizationContext ui)
    {
        string tmp = Exe + ".new", old = Exe + ".old";
        try
        {
            using (var wc = new WebClient()) { wc.Headers["User-Agent"] = "ClaudeCodexUsageWinTray"; wc.DownloadFile(rel.Url, tmp); }
            var bytes = File.ReadAllBytes(tmp);
            bool ok = bytes.Length == rel.Size && bytes.Length > 2 && bytes[0] == 'M' && bytes[1] == 'Z';
            if (ok && rel.Digest != null && rel.Digest.StartsWith("sha256:"))   // GitHub가 주는 sha256 값이 있으면 맞춰 본다
                using (var sha = SHA256.Create())
                    ok = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").Equals(rel.Digest.Substring(7), StringComparison.OrdinalIgnoreCase);
            if (!ok) { File.Delete(tmp); return false; }
            if (File.Exists(old)) File.Delete(old);
            File.Move(Exe, old);
            try { File.Move(tmp, Exe); }
            catch { File.Move(old, Exe); throw; }
            Process.Start(Exe, "--updated");
            ui.Post(delegate { Application.Exit(); }, null);
            return true;
        }
        catch { try { File.Delete(tmp); } catch { } return false; }
    }
}

class Release { public string Tag, Url, Digest; public long Size; }
