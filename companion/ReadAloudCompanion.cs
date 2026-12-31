// No network calls, screenshots, simulated input, or chat storage access.
// Accessibility reads run only after the user launches the companion.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;

namespace ReadAloudCompanion {
    public class Snapshot {
        public string Context = "", Key = "", Text = "", Status = "";
        public bool Busy;
        public bool IsDot;
        public bool GenericStop;
        public bool ExplicitStop;
        public bool Targeted;
        public bool FastStart;
    }

    // Kept independent of UI Automation so startup, streaming and navigation
    // behaviour can be tested without reading a live application's interface.
    public class CompletionTracker {
        // Keep identity across a disappearing role label. Never substitute saved text.
        Snapshot pendingDot;
        DateTime dotDeadline;
        public bool Recover(Snapshot s, DateTime now) {
            if (now >= dotDeadline || (pendingDot != null && s.Context != "" && s.Context != pendingDot.Context))
                pendingDot = null;
            if (s.IsDot && s.Text.Length > 0 && s.Key.Length > 0) {
                pendingDot = s;
                dotDeadline = now.AddSeconds(12);
                return false;
            }
            if (pendingDot == null || s.Context != pendingDot.Context) return false;
            if (s.Text.Length == 0) return false;
            if (s.Key == pendingDot.Key && s.Text.StartsWith(pendingDot.Text, StringComparison.Ordinal)) {
                s.IsDot = true;
                if (s.GenericStop) s.Busy = s.ExplicitStop;
                pendingDot = s;
                return true;
            }
            return false;
        }
        class State {
            public string Candidate = "", Delivered = "";
            public DateTime Changed;
            public bool Busy;
            public bool ConfirmedEnd;
            public int Generation;
        }
        readonly Dictionary<string, State> contexts = new Dictionary<string, State>();
        public Snapshot Observe(Snapshot s, DateTime now) {
            if (String.IsNullOrEmpty(s.Context)) return null;
            State state;
            string candidate = s.Key + "\n" + s.Text;
            if (!contexts.TryGetValue(s.Context, out state)) {
                if (contexts.Count >= 64) contexts.Clear();
                state = new State { Candidate = candidate, Delivered = candidate, Changed = now, Busy = s.Busy };
                contexts.Add(s.Context, state);
                return null; // Never read the existing history when first opening a chat.
            }
            if (s.Busy) {
                state.ConfirmedEnd = false;
                if (!state.Busy) { state.Generation++; state.Delivered = ""; }
                state.Busy = true;
                state.Candidate = candidate;
                state.Changed = now;
                return null;
            }
            if (state.Busy) { state.Busy = false; state.ConfirmedEnd = true; state.Delivered = ""; state.Changed = now; }
            if (candidate != state.Candidate) {
                if (state.Candidate == state.Delivered) state.ConfirmedEnd = false;
                state.Candidate = candidate; state.Changed = now;
            }
            double settleSeconds = s.FastStart && s.IsDot ? 0.30 : state.ConfirmedEnd ? 0.75 : s.FastStart ? 1 : s.IsDot ? 1.5 : 5;
            if (String.IsNullOrWhiteSpace(s.Text) || candidate == state.Delivered || (now - state.Changed).TotalSeconds < settleSeconds) return null;
            return new Snapshot { Context = s.Context, Key = s.Key + ":" + state.Generation, Text = s.Text };
        }
        public void Acknowledge(Snapshot s) {
            pendingDot = null;
            State state;
            if (contexts.TryGetValue(s.Context, out state)) state.Delivered = state.Candidate;
        }
        public bool Pending(Snapshot s) {
            State state;
            return !s.Busy && s.Text.Length > 0 && contexts.TryGetValue(s.Context, out state) && state.Candidate != state.Delivered;
        }
        public void SuppressPending() {
            pendingDot = null;
            foreach (State state in contexts.Values) state.Delivered = state.Candidate;
        }
    }

    public class AccessibleNode {
        public AutomationElement Element;
        public string Name = "", Id = "", Kind = "", Key = "";
        public List<AccessibleNode> Children = new List<AccessibleNode>();
    }

    public static class AnswerSelector {
        static readonly Regex AssistantId = new Regex(@"(?:^|[-_])assistant(?:$|[-_])", RegexOptions.IgnoreCase);
        public static bool IsAssistant(AccessibleNode n) {
            return AssistantId.IsMatch(n.Id) || Regex.IsMatch(n.Name.Trim(), @"^(ChatGPT said|Codex said|Dot said|Dot|Assistant said|Assistant):?$", RegexOptions.IgnoreCase);
        }
        static bool IsUser(AccessibleNode n) {
            return Regex.IsMatch(n.Name.Trim(), @"^(You said|User):?$", RegexOptions.IgnoreCase)
                || Regex.IsMatch(n.Id, @"(?:^|[-_])user(?:$|[-_])", RegexOptions.IgnoreCase);
        }
        static IEnumerable<AccessibleNode> Flatten(AccessibleNode n) {
            yield return n;
            foreach (AccessibleNode child in n.Children) foreach (AccessibleNode item in Flatten(child)) yield return item;
        }
        static IEnumerable<string> Texts(AccessibleNode n) {
            // Interactive controls and composer fields are never answer text.
            if (n.Kind == "Button" || n.Kind == "Edit" || n.Kind == "MenuItem" || n.Kind == "ToolBar") yield break;
            if (IsAssistant(n) || IsUser(n)) {
                foreach (AccessibleNode c in n.Children) foreach (string t in Texts(c)) yield return t;
                yield break;
            }
            if ((n.Kind == "Text" || n.Kind == "DocumentText") && !String.IsNullOrWhiteSpace(n.Name)) { yield return n.Name; yield break; }
            foreach (AccessibleNode c in n.Children) foreach (string t in Texts(c)) yield return t;
        }
        internal static bool Blocks(string label, bool dot) {
            return (!dot && label.Trim().Equals("Stop", StringComparison.OrdinalIgnoreCase))
                || Regex.IsMatch(label.Trim(), @"^Stop (generating|response|streaming)$", RegexOptions.IgnoreCase);
        }
        public static Snapshot Select(AccessibleNode root, string window) {
            List<AccessibleNode> nodes = Flatten(root).ToList();
            AccessibleNode lastHeading = nodes.LastOrDefault(n => Regex.IsMatch(n.Name.Trim(), @"^(ChatGPT said|Codex said|Dot said|Dot|Assistant said|Assistant):?$", RegexOptions.IgnoreCase));
            bool isDot = lastHeading != null && Regex.IsMatch(lastHeading.Name.Trim(), @"^Dot(?: said)?:?$", RegexOptions.IgnoreCase);
            bool explicitStop = nodes.Any(n => n.Kind == "Button" && Blocks(n.Name, true));
            bool generic = nodes.Any(n => n.Kind == "Button" && n.Name.Trim().Equals("Stop", StringComparison.OrdinalIgnoreCase));
            bool busy = explicitStop || (generic && !isDot);
            string key = "", text = "";
            // Explicit assistant message containers are preferred over headings.
            foreach (AccessibleNode n in nodes.Where(IsAssistant)) {
                string body = String.Join("\n", Texts(n)).Trim();
                if (body.Length > 0) { key = n.Key; text = body; }
            }
            // Some Chromium accessibility trees expose sibling role headings.
            // Read only between the last assistant heading and the next role.
            if (text.Length == 0 || (isDot && lastHeading.Kind == "Text" && lastHeading.Children.Count == 0 && nodes.FindLastIndex(IsAssistant) == nodes.IndexOf(lastHeading))) {
                int start = nodes.FindLastIndex(IsAssistant);
                if (start >= 0) {
                    key = nodes[start].Key;
                    var parts = new List<string>();
                    for (int i = start + 1; i < nodes.Count; i++) {
                        AccessibleNode n = nodes[i];
                        if (IsUser(n) || IsAssistant(n)) break;
                        if (n.Kind == "Text" && !String.IsNullOrWhiteSpace(n.Name)) parts.Add(n.Name);
                    }
                    text = String.Join("\n", parts).Trim();
                }
            }
            // The window identifies the observation context. A new message key
            // distinguishes replies; generation transitions cover repeated text.
            return new Snapshot { Context = window, Key = key, Text = text, Busy = busy, IsDot = isDot, GenericStop = generic, ExplicitStop = explicitStop,
                Status = text.Length == 0 ? "No identifiable assistant answer. Use Read clipboard." : busy ? "Answer still generating..." : "Watching for a completed answer..." };
        }
    }

    static class AccessibilityReader {
        static AutomationElement target;
        static string targetKey;
        static bool streaming;
        internal static void ForgetAnswer() { target = null; }
        static string context;
        static DateTime expires;
        static CacheRequest Request(TreeScope scope) {
            var request = new CacheRequest { TreeScope = scope, TreeFilter = Automation.ControlViewCondition };
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.AutomationIdProperty);
            request.Add(AutomationElement.ControlTypeProperty);
            request.Add(AutomationElement.RuntimeIdProperty);
            return request;
        }
        static AccessibleNode Cached(AutomationElement e, ref int budget, int depth) {
            if (--budget < 0 || depth > 40) throw new InvalidOperationException("Oversized answer tree");
            var n = new AccessibleNode { Element = e, Name = e.Cached.Name ?? "", Id = e.Cached.AutomationId ?? "",
                Kind = e.Cached.ControlType.ProgrammaticName.Replace("ControlType.", ""),
                Key = String.Join(".", ((int[])e.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty)).Select(v => v.ToString())) };
            if (n.Kind != "Button" && n.Kind != "Edit" && n.Kind != "MenuItem" && n.Kind != "ToolBar" && e.CachedChildren != null)
                foreach (AutomationElement child in e.CachedChildren) n.Children.Add(Cached(child, ref budget, depth + 1));
            return n;
        }
        internal static AccessibleNode FindAnswerGroup(AccessibleNode n, string key) {
            if (String.IsNullOrEmpty(key)) return null;
            foreach (var child in n.Children) {
                if (child.Key == key && AnswerSelector.IsAssistant(child))
                    return child.Children.Count == 0 ? n : child;
                var match = FindAnswerGroup(child, key);
                if (match != null) return match;
            }
            return null;
        }
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        public static Snapshot ReadForeground() {
            IntPtr hwnd = GetForegroundWindow();
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            string name;
            try { name = Process.GetProcessById((int)pid).ProcessName; }
            catch { return new Snapshot { Status = "Waiting for Codex or ChatGPT to be foreground." }; }
            if (!name.Equals("Codex", StringComparison.OrdinalIgnoreCase) && !name.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase))
                return new Snapshot { Status = "Waiting for Codex or ChatGPT to be foreground." };
            // No element clicks, focus changes, keyboard input, clipboard writes,
            // or access to other apps. A bounded read of this window only.
            var watch = Stopwatch.StartNew();
            int count = 0;
            var window = AutomationElement.FromHandle(hwnd);
            string current = pid + ":" + hwnd + ":" + window.Current.Name;
            try {
                int budget = 2000;
                if (target != null && current == context && DateTime.UtcNow < expires) {
                    var group = Cached(target.GetUpdatedCache(Request(TreeScope.Subtree)), ref budget, 0);
                    var answer = AnswerSelector.Select(group, current);
                    if (answer.Text.Length > 0 && answer.Key == targetKey && answer.IsDot && GetForegroundWindow() == hwnd) {
                        // The generation button can live outside the answer group.
                        using (Request(TreeScope.Element).Activate()) {
                            var buttons = window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                            foreach (AutomationElement button in buttons) {
                                string label = (button.Cached.Name ?? "").Trim();
                                if (AnswerSelector.Blocks(label, answer.IsDot)) answer.Busy = true;
                                if (label.Equals("Stop", StringComparison.OrdinalIgnoreCase)) answer.GenericStop = true;
                            }
                        }
                        answer.Targeted = true;
                        // Confirm the end of streaming against the full window before speaking.
                        if (!streaming || answer.Busy)
                            return GetForegroundWindow() == hwnd ? answer : new Snapshot();
                    }
                }
                target = null;
                budget = 2000;
                var tree = Cached(window.GetUpdatedCache(Request(TreeScope.Subtree)), ref budget, 0);
                var result = AnswerSelector.Select(tree, current);
                if (result.IsDot && result.Text.Length > 0) {
                    var group = FindAnswerGroup(tree, result.Key);
                    if (group != null && group != tree && AnswerSelector.Select(group, current).Text == result.Text) {
                        target = group.Element;
                        targetKey = result.Key;
                        streaming = result.Busy;
                        context = current;
                        expires = DateTime.UtcNow.AddMilliseconds(result.Busy ? 4000 : 1450);
                    }
                }
                if (result.Text.Length > 0 || result.Busy) return GetForegroundWindow() == hwnd ? result : new Snapshot();
            } catch (Exception) { target = null; } // Older providers may lack cache support.
            watch.Restart();
            AccessibleNode root = ReadNode(window, watch, ref count, 0);
            if (count >= 2000 || watch.ElapsedMilliseconds > 1500)
                return new Snapshot { Status = "Accessibility tree too large. Use Read clipboard." };
            return AnswerSelector.Select(root, pid + ":" + hwnd + ":" + root.Name);
        }
        static AccessibleNode ReadNode(AutomationElement e, Stopwatch watch, ref int count, int depth) {
            var n = new AccessibleNode();
            if (count >= 2000 || depth >= 40 || watch.ElapsedMilliseconds > 1500) return n;
            count++;
            try {
                n.Name = e.Current.Name ?? "";
                n.Id = e.Current.AutomationId ?? "";
                n.Kind = e.Current.ControlType.ProgrammaticName.Replace("ControlType.", "");
                n.Key = String.Join(".", e.GetRuntimeId().Select(v => v.ToString()));
                if (n.Kind == "Button" || n.Kind == "Edit" || n.Kind == "MenuItem" || n.Kind == "ToolBar") return n;
                TreeWalker walker = TreeWalker.ControlViewWalker;
                AutomationElement child = walker.GetFirstChild(e);
                while (child != null && count < 2000 && watch.ElapsedMilliseconds <= 1500) {
                    n.Children.Add(ReadNode(child, watch, ref count, depth + 1));
                    child = walker.GetNextSibling(child);
                }
            } catch (ElementNotAvailableException) { }
            return n;
        }
    }

    sealed class CompanionForm : Form {
        readonly string reader;
        readonly CompletionTracker tracker = new CompletionTracker();
        readonly Label status = new Label();
        readonly CheckBox automatic = new CheckBox();
        readonly CheckBox fastStart = new CheckBox();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly SemaphoreSlim commands = new SemaphoreSlim(1, 1);
        bool polling;
        int epoch;
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        bool startHidden, exiting;
        protected override void SetVisibleCore(bool visible) {
            if (visible && startHidden) {
                startHidden = false;
                if (!IsHandleCreated) CreateHandle();
                visible = false;
            }
            base.SetVisibleCore(visible);
        }
        internal void Quit() { exiting = true; Close(); }
        public CompanionForm(string path, bool watch, bool trayStart) {
            startHidden = trayStart;
            reader = path;
            Text = "Read Aloud Companion";
            ClientSize = new Size(540, 240);
            MinimumSize = new Size(500, 280);
            Font = new Font("Segoe UI", 10);
            var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), AutoScroll = true };
            automatic.Text = "Watch completed answers in foreground Codex / ChatGPT";
            automatic.AutoSize = true;
            automatic.Checked = watch;
            automatic.CheckedChanged += delegate { epoch++; tracker.SuppressPending(); };
            layout.Controls.Add(automatic);
            fastStart.Text = "Fast start (Dot 0.3 s, others 1 s; may read early)";
            fastStart.AutoSize = true; fastStart.Checked = true;
            layout.Controls.Add(fastStart);
            status.AutoSize = false; status.Size = new Size(490, 55); status.Text = watch ? "Open a chat, then request a new answer. Existing history is skipped." : "Watching paused. Click Auto on, switch to Chat or Work, then request a new answer.";
            layout.Controls.Add(status);
            AddButton(layout, "Read clipboard", async delegate {
                if (!Clipboard.ContainsText()) { status.Text = "Clipboard has no text."; return; }
                await Command("On", null, null);
                await Command("Test", Clipboard.GetText(), null);
            });
            AddButton(layout, "Stop", async delegate { epoch++; tracker.SuppressPending(); await Command("Stop", null, null); });
            AddButton(layout, "Auto on", async delegate { await Command("On", null, null); automatic.Checked = true; });
            AddButton(layout, "Auto off", async delegate { automatic.Checked = false; await Command("Off", null, null); });
            AddButton(layout, "Slower", async delegate { await Command("Slower", null, null); });
            AddButton(layout, "Faster", async delegate { await Command("Faster", null, null); });
            AddButton(layout, "Hazel", async delegate { await Command("Voice", null, "Microsoft Hazel Desktop"); });
            AddButton(layout, "Kokoro Heart", async delegate { await Command("Voice", null, "af_heart"); });
            AddButton(layout, "Kokoro Emma", async delegate { await Command("Voice", null, "bf_emma"); });
            AddButton(layout, "George", async delegate { await Command("Voice", null, "Microsoft George"); });
            AddButton(layout, "Susan", async delegate { await Command("Voice", null, "Microsoft Susan"); });
            Controls.Add(layout);
            tray.Icon = SystemIcons.Information; tray.Text = "Read Aloud Companion"; tray.Visible = true;
            var menu = new ContextMenuStrip();
            menu.Items.Add("Show controls", null, delegate { Show(); WindowState = FormWindowState.Normal; Activate(); });
            menu.Items.Add("Stop speech", null, async delegate { epoch++; tracker.SuppressPending(); await Command("Stop", null, null); });
            menu.Items.Add("Exit", null, delegate { Quit(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { Show(); WindowState = FormWindowState.Normal; Activate(); };
            Resize += delegate { if (WindowState == FormWindowState.Minimized) Hide(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (!exiting && e.CloseReason == CloseReason.UserClosing) {
                    e.Cancel = true;
                    Hide();
                }
            };
            FormClosed += delegate { timer.Stop(); tray.Dispose(); };
            timer.Interval = 500; timer.Tick += Poll; timer.Start();
        }
        void AddButton(FlowLayoutPanel panel, string text, Func<Task> handler) {
            var button = new Button { Text = text, AutoSize = true, Padding = new Padding(3), Margin = new Padding(3) };
            button.Click += async delegate { try { await handler(); } catch (Exception e) { status.Text = e.Message; } };
            panel.Controls.Add(button);
        }
        async void Poll(object sender, EventArgs args) {
            if (polling || !automatic.Checked) return;
            polling = true;
            int revision = epoch;
            try {
                var detectionWatch = Stopwatch.StartNew();
                Snapshot snapshot = await Task.Run(() => AccessibilityReader.ReadForeground());
                long detectionMs = detectionWatch.ElapsedMilliseconds;
                if (revision != epoch || !automatic.Checked) return;
                bool recovered = tracker.Recover(snapshot, DateTime.UtcNow);
                snapshot.FastStart = fastStart.Checked;
                status.Text = snapshot.Status;
                Snapshot ready = tracker.Observe(snapshot, DateTime.UtcNow);
                timer.Interval = snapshot.IsDot && snapshot.FastStart && ready == null && tracker.Pending(snapshot) ? 110 : 500;
                if (ready != null || (!(snapshot.IsDot && snapshot.Busy) && !tracker.Pending(snapshot))) AccessibilityReader.ForgetAnswer();
                LogTiming(new { stage = "detection", recovered = recovered, milliseconds = detectionMs, targeted = snapshot.Targeted, busy = snapshot.Busy, genericStop = snapshot.GenericStop, dot = snapshot.IsDot, fast = snapshot.FastStart, characters = snapshot.Text.Length, ready = ready != null });
                if (ready == null) return;
                var dispatchWatch = Stopwatch.StartNew();
                string result = await Command("Companion", json.Serialize(new { text = ready.Text, id = ready.Key }), null);
                LogTiming(new { stage = "reader_dispatch", milliseconds = dispatchWatch.ElapsedMilliseconds });
                // A disabled engine is deliberate, so do not replay this answer
                // later when the user turns automatic reading back on.
                tracker.Acknowledge(ready);
                status.Text = result;
            } catch (Exception e) { status.Text = "Detection unavailable: " + e.Message + " Use Read clipboard."; }
            finally { polling = false; }
        }
        void LogTiming(object details) {
            try {
                string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexReadAloud");
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "companion-timing.jsonl");
                if (File.Exists(path) && new FileInfo(path).Length > 65536) File.WriteAllText(path, "");
                File.AppendAllText(path, json.Serialize(new { utc = DateTime.UtcNow.ToString("o"), timing = details }) + Environment.NewLine, new UTF8Encoding(false));
            } catch { /* Diagnostics must not interrupt playback. No answer text is logged. */ }
        }
        async Task<string> Command(string mode, string text, string value) {
            await commands.WaitAsync();
            try {
                string arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File " + Quote(reader) + " -Mode " + mode;
                // Text is always JSON on stdin, never interpolated as shell code.
                if (mode == "Test") {
                    // Test mode has an argument interface; use encoded PowerShell
                    // with a JSON literal decoded inside it, not answer source.
                    string literal = Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? ""));
                    string script = "& '" + reader.Replace("'", "''") + "' -Mode Test -Text ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + literal + "')))";
                    arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
                }
                if (value != null) arguments += " -Value " + Quote(value);
                string result = await Task.Run(() => {
                    var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"), arguments) {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                        RedirectStandardOutput = true, RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                    };
                    using (Process p = Process.Start(info)) {
                        Task<string> output = p.StandardOutput.ReadToEndAsync();
                        Task<string> error = p.StandardError.ReadToEndAsync();
                        if (mode == "Companion") {
                            byte[] bytes = Encoding.UTF8.GetBytes(text ?? "{}");
                            p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        }
                        p.StandardInput.Close();
                        if (!p.WaitForExit(30000)) { p.Kill(); throw new Exception("Reader command timed out."); }
                        Task.WaitAll(output, error);
                        if (p.ExitCode != 0) throw new Exception(error.Result.Trim());
                        return output.Result.Trim();
                    }
                });
                status.Text = result;
                return result;
            } finally { commands.Release(); }
        }
        static string Quote(string value) { return "\"" + value.Replace("\"", "") + "\""; }
    }

    static class Program {
        [STAThread] static int Main(string[] args) {
            if (args.Contains("--self-test")) return SelfTest();
            string reader = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scripts", "reader.ps1");
            if (!File.Exists(reader)) reader = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "plugins", "read-aloud", "scripts", "reader.ps1"));
            int index = Array.IndexOf(args, "--reader");
            if (index >= 0 && index + 1 < args.Length) reader = Path.GetFullPath(args[index + 1]);
            if (!File.Exists(reader)) { MessageBox.Show("Cannot find reader.ps1. Launch with --reader <path>.", "Read Aloud Companion"); return 1; }
            bool created;
            using (var mutex = new Mutex(true, "Local\\CodexReadAloudCompanion", out created)) {
                if (!created) { MessageBox.Show("The companion is already running. Use its tray icon."); return 0; }
                Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new CompanionForm(reader, !args.Contains("--paused"), args.Contains("--tray")));
            }
            return 0;
        }
        static void Check(bool condition, string label) { if (!condition) throw new Exception(label); }
        static int SelfTest() {
            try {
                using (var form = new CompanionForm("", false, true)) {
                    form.Visible = true;
                    Check(!form.Visible && form.IsHandleCreated, "tray launch");
                    form.Opacity = 0;
                    form.Show();
                    Check(form.Visible, "restore controls");
                    form.Close();
                    Check(!form.Visible && !form.IsDisposed, "close hides controls");
                    form.Show();
                    Check(form.Visible, "restore after close");
                    form.Quit();
                    Check(form.IsDisposed, "explicit exit");
                }
                DateTime t = DateTime.UtcNow;
                var brief = new CompletionTracker();
                var flash = new Snapshot { Context="brief", Key="old", IsDot=true, FastStart=true, Text="Previous" };
                brief.Observe(flash,t);
                flash.Key="new"; flash.Text=new string('x',30);
                brief.Observe(flash,t.AddSeconds(1));
                Check(brief.Observe(flash,t.AddMilliseconds(1220)) == null, "avoid premature Dot submission");
                var quick = brief.Observe(flash,t.AddMilliseconds(1330));
                Check(quick != null, "stable Dot reply queued before 511 ms label loss");
                brief.Acknowledge(quick);
                Check(brief.Observe(flash,t.AddMilliseconds(1440)) == null, "single fast submission");
                flash.Text="Still writing"; flash.Busy=true;
                Check(brief.Observe(flash,t.AddMilliseconds(1511)) == null, "busy Dot stays silent");
                var gap = new CompletionTracker();
                var partial = new Snapshot { Context="dot", Key="msg", Text="Opening", IsDot=true, Busy=true };
                gap.Recover(partial,t);
                gap.Observe(partial,t);
                var missing = new Snapshot { Context="dot" };
                Check(!gap.Recover(missing,t.AddSeconds(1)) && gap.Observe(missing,t.AddSeconds(1)) == null, "gap cannot speak partial text");
                var resumed = new Snapshot { Context="dot", Key="msg", Text="Opening and ending.", FastStart=true, GenericStop=true, Busy=true };
                Check(gap.Recover(resumed,t.AddSeconds(2)), "same message resumes without Dot heading");
                gap.Observe(resumed,t.AddSeconds(2));
                var complete = gap.Observe(resumed,t.AddSeconds(3));
                Check(complete != null && complete.Text == resumed.Text, "speak fresh completed text");
                gap.Acknowledge(complete);
                Check(gap.Observe(resumed,t.AddSeconds(5)) == null, "no replay");
                gap.Recover(partial,t);
                Check(!gap.Recover(new Snapshot { Context="other", Key="msg", Text="Opening" },t.AddSeconds(1)), "never recover across conversations");
                var tracker = new CompletionTracker();
                var s = new Snapshot { Context = "chat", Key = "1", Text = "Old answer" };
                Check(tracker.Observe(s, t) == null, "startup must skip history");
                Check(tracker.Observe(s, t.AddSeconds(10)) == null, "history stays silent");
                s.Busy = true; tracker.Observe(s, t.AddSeconds(11));
                s.Text = "Partial"; Check(tracker.Observe(s, t.AddSeconds(20)) == null, "never read during streaming");
                s.Busy = false; s.Text = "Complete answer"; tracker.Observe(s, t.AddSeconds(21));
                Check(tracker.Observe(s, t.AddSeconds(21.5)) == null, "brief settling after observed generation end");
                Snapshot done = tracker.Observe(s, t.AddSeconds(22)); Check(done != null, "read within one second of observed end");
                tracker.Acknowledge(done); Check(tracker.Observe(s, t.AddSeconds(40)) == null, "deduplicate polling");
                s.Busy = true; tracker.Observe(s, t.AddSeconds(41)); s.Busy = false; tracker.Observe(s, t.AddSeconds(42));
                Check(tracker.Observe(s, t.AddSeconds(48)) != null, "repeated identical answer after generation");
                tracker.SuppressPending(); Check(tracker.Observe(s, t.AddSeconds(60)) == null, "stop suppresses pending answer");
                s.Context = "other chat"; Check(tracker.Observe(s, t.AddSeconds(70)) == null, "new chat skips old history");
                s.Key = "new answer"; s.Text = "No generation signal";
                tracker.Observe(s, t.AddSeconds(71));
                Check(tracker.Observe(s, t.AddSeconds(72)) == null, "retain conservative fallback without generation signal");
                Check(tracker.Observe(s, t.AddSeconds(76)) != null, "fallback settles after five seconds");
                s.Context = "Dot chat"; s.IsDot = true;
                tracker.Observe(s, t.AddSeconds(80));
                s.Key = "Dot reply"; s.Text = "New Dot answer";
                tracker.Observe(s, t.AddSeconds(81));
                Check(tracker.Pending(s), "cache while settling");
                Check(tracker.Observe(s, t.AddSeconds(82)) == null, "Dot still briefly settles");
                var settled = tracker.Observe(s, t.AddSeconds(82.5));
                Check(settled != null, "Dot fallback completes at 1.5 seconds");
                tracker.Acknowledge(settled);
                Check(!tracker.Pending(s), "discard cached answer after delivery");
                s.Busy = true;
                Check(tracker.Observe(s, t.AddSeconds(90)) == null, "Dot never reads while generation is detected");
                s.Context = "Generic assistant ID"; s.Busy = false; s.IsDot = false; s.FastStart = true;
                tracker.Observe(s, t.AddSeconds(100));
                s.Text = "Answer without a Dot label";
                tracker.Observe(s, t.AddSeconds(101));
                Check(tracker.Observe(s, t.AddSeconds(101.5)) == null, "fast mode still settles briefly");
                Check(tracker.Observe(s, t.AddSeconds(102)) != null, "fast mode does not depend on Dot heading");
                s.Busy = true;
                Check(tracker.Observe(s, t.AddSeconds(110)) == null, "fast mode still suppresses active generation");
                var tree = new AccessibleNode { Children = new List<AccessibleNode> {
                    new AccessibleNode { Kind = "Text", Name = "Sidebar secret" },
                    new AccessibleNode { Id = "message-assistant-1", Key = "a", Children = new List<AccessibleNode> {
                        new AccessibleNode { Kind = "Text", Name = "2." },
                        new AccessibleNode { Kind = "Button", Name = "Copy" },
                        new AccessibleNode { Kind = "Edit", Name = "Private draft" } } } } };
                Check(AnswerSelector.Select(tree, "window").Text == "2.", "only assistant text, no controls/draft/sidebar");
                tree.Children.Clear(); tree.Children.Add(new AccessibleNode { Kind = "Text", Name = "You said:" });
                tree.Children.Add(new AccessibleNode { Kind = "Text", Name = "Question" });
                tree.Children.Add(new AccessibleNode { Kind = "Text", Name = "ChatGPT said:", Key = "b" });
                tree.Children.Add(new AccessibleNode { Kind = "Text", Name = "Newest reply" });
                tree.Children.Add(new AccessibleNode { Kind = "Button", Name = "Stop generating" });
                Snapshot selected = AnswerSelector.Select(tree, "window");
                Check(selected.Text == "Newest reply" && selected.Busy, "heading selector and generation control");
                foreach (string heading in new[] { "Dot said:", "Dot:", "Dot" }) {
                    tree.Children[2].Name = heading;
                    selected = AnswerSelector.Select(tree, "window");
                    Check(selected.Text == "Newest reply" && selected.Busy && selected.IsDot, "Dot heading: " + heading);
                    var outer = new AccessibleNode { Children = new List<AccessibleNode> { tree } };
                    Check(AccessibilityReader.FindAnswerGroup(outer, selected.Key) == tree, "locate Dot siblings");
                    Check(AccessibilityReader.FindAnswerGroup(outer, "stale") == null, "missing answer requires rescan");
                }
                tree.Children.Last().Name = "Stop";
                tree.Children.Insert(0, new AccessibleNode { Id = "message-assistant-1", Children = new List<AccessibleNode> {
                    new AccessibleNode { Kind = "Text", Name = "Old reply" } } });
                var dotReply = AnswerSelector.Select(tree, "window");
                Check(dotReply.GenericStop && !dotReply.Busy && dotReply.Text == "Newest reply", "generic Stop cannot block latest Dot heading");
                Check(AnswerSelector.Blocks("Stop", false) && AnswerSelector.Blocks("Stop generating", true), "generation guards");
                tree.Children.Clear(); tree.Children.Add(new AccessibleNode { Kind = "Text", Name = "Unlabelled text" });
                Check(AnswerSelector.Select(tree, "window").Text == "", "fail closed without assistant marker");
                Console.WriteLine("Companion fixture tests passed."); return 0;
            } catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        }
    }
}
