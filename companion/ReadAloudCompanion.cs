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
        public bool Recovered, PlainStopOnly;
        public bool AnswerActions;
        public bool Targeted;
        public bool FastStart;
        public string Route = "tree";
    }

    // Kept independent of UI Automation so startup, streaming and navigation
    // behaviour can be tested without reading a live application's interface.
    public class CompletionTracker {
        string dotWindow, dotKey, dotText;
        DateTime dotUntil;
        void FollowDot(Snapshot s, DateTime now) {
            if (dotWindow != s.Context || now >= dotUntil) dotText = null;
            if (String.IsNullOrWhiteSpace(s.Text)) return;
            string text = Regex.Replace(s.Text, @"\s+", " ").Trim();
            if (s.IsDot) {
                if (dotText != null && text == dotText && s.Key != dotKey && (s.Route == "document" || dotKey.StartsWith("document:")))
                    s.Key = dotKey;
                dotWindow = s.Context;
                dotKey = s.Key;
                dotText = text;
                dotUntil = now.AddSeconds(12);
                return;
            }
            // Full-window scans may return a replacement accessibility element.
            // Require continuous matching text, never length alone.
            if (dotText == null || dotText.Length < 12 || !text.StartsWith(dotText, StringComparison.Ordinal)) {
                dotText = null;
                return;
            }
            if (text.Length > dotText.Length) dotUntil = now.AddSeconds(12);
            dotText = text;
            s.IsDot = s.Recovered = true;
            s.Key = dotKey;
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
            FollowDot(s, now);
            if (String.IsNullOrEmpty(s.Context)) return null;
            // A bare Stop can belong to a different task or the audio controls.
            // Only explicit generation signals veto a confirmed answer footer.
            if (s.PlainStopOnly && (s.IsDot || s.AnswerActions)) s.Busy = false;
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
            double settleSeconds = s.AnswerActions ? 0.4 :
                s.PlainStopOnly && s.IsDot ? (s.FastStart ? 1 : 3) :
                state.ConfirmedEnd ? 0.75 : s.FastStart ? 1 : s.IsDot ? 1.5 : 5;
            if (String.IsNullOrWhiteSpace(s.Text) || candidate == state.Delivered || (now - state.Changed).TotalSeconds < settleSeconds) return null;
            return new Snapshot { Context = s.Context, Key = s.Key + ":" + state.Generation, Text = s.Text };
        }
        public void Acknowledge(Snapshot s) {
            State state;
            if (contexts.TryGetValue(s.Context, out state)) state.Delivered = state.Candidate;
        }
        public bool Pending(Snapshot s) {
            State state;
            return !s.Busy && s.Text.Length > 0 && contexts.TryGetValue(s.Context, out state) && state.Candidate != state.Delivered;
        }
        public void SuppressPending() {
            dotText = null;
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
        internal static IEnumerable<string> Texts(AccessibleNode n) {
            // Interactive controls and composer fields are never answer text.
            if (n.Kind == "Button" || n.Kind == "Edit" || n.Kind == "MenuItem" || n.Kind == "ToolBar") yield break;
            if (IsAssistant(n) || IsUser(n)) {
                foreach (AccessibleNode c in n.Children) foreach (string t in Texts(c)) yield return t;
                yield break;
            }
            if ((n.Kind == "Text" || n.Kind == "DocumentText") && !String.IsNullOrWhiteSpace(n.Name)) { yield return n.Name; yield break; }
            foreach (AccessibleNode c in n.Children) foreach (string t in Texts(c)) yield return t;
        }
        public static Snapshot Select(AccessibleNode root, string window) {
            List<AccessibleNode> nodes = Flatten(root).ToList();
            bool explicitStop = nodes.Any(n => n.Kind == "Button" && Regex.IsMatch(n.Name.Trim(), @"^Stop (generating|response|streaming)$", RegexOptions.IgnoreCase));
            bool busy = explicitStop || nodes.Any(n => n.Kind == "Button" && n.Name.Trim().Equals("Stop", StringComparison.OrdinalIgnoreCase));
            // Resolve the role and body from a single turn, including mixed layouts.
            var role = nodes.LastOrDefault(n => n.Kind != "Button" && n.Kind != "Edit" && (IsUser(n) || IsAssistant(n)));
            bool isDot = role != null && Regex.IsMatch(role.Name.Trim(), @"^Dot(?: said)?:?$", RegexOptions.IgnoreCase);
            string key = "", text = "";
            if (role != null && IsAssistant(role)) {
                key = role.Key;
                text = String.Join("\n", Texts(role)).Trim();
                if (text.Length == 0) {
                    var parent = nodes.FirstOrDefault(n => n.Children.Contains(role));
                    if (parent != null) {
                        var siblings = parent.Children.SkipWhile(n => n != role).Skip(1)
                            .TakeWhile(n => n.Kind != "Edit" && n.Kind != "ToolBar" && n.Kind != "Button"
                                && !Flatten(n).Any(m => IsAssistant(m) || IsUser(m)));
                        text = String.Join("\n", siblings.SelectMany(Texts)).Trim();
                    }
                }
            }
            // Chromium can wrap the role heading and the body in separate groups.
            // Require a response footer before accepting text outside the role's parent.
            bool wrapped = false;
            if (isDot && text.Length == 0) {
                var reading = new List<string>();
                foreach (var item in nodes.Skip(nodes.IndexOf(role)+1)) {
                    if (item.Kind == "Edit" || item.Kind == "MenuItem" || IsUser(item) || IsAssistant(item)) break;
                    if (item.Kind == "Button") {
                        if (Regex.IsMatch(item.Name.Trim(), @"^(Copy (response|message|answer)|Good response|Bad response|Regenerate response)$", RegexOptions.IgnoreCase)) {
                            text = String.Join("\n",reading).Trim();
                            wrapped = text.Length > 0;
                        }
                        break;
                    }
                    if (item.Kind == "Text" && item.Children.Count == 0) reading.Add(item.Name);
                }
            }
            bool actions = false;
            if (role != null && text.Length > 0) {
                // Never count previous turns' actions or a code block's Copy button.
                var tail = nodes.Skip(nodes.IndexOf(role) + 1).TakeWhile(n => n.Kind != "Edit").ToList();
                int end = tail.FindLastIndex(n => n.Kind == "Text" || n.Kind == "DocumentText");
                actions = end >= 0 && tail.Skip(end + 1).Any(n => n.Kind == "Button" &&
                    Regex.IsMatch(n.Name.Trim(), @"^(Copy (response|answer|message)|Good response|Bad response|Regenerate response|Read aloud)$", RegexOptions.IgnoreCase));
            }
            // The window identifies the observation context. A new message key
            // distinguishes replies; generation transitions cover repeated text.
            return new Snapshot { Context = window, Key = key, Text = text, Busy = busy, IsDot = isDot, PlainStopOnly = busy && !explicitStop, AnswerActions = actions, Route = wrapped ? "wrapped" : "tree",
                Status = text.Length == 0 ? "No identifiable assistant answer. Use Read clipboard." : busy ? "Answer still generating..." : "Watching for a completed answer..." };
        }
    }

    static class AccessibilityReader {
        // Read the app's rendered text ranges in one operation, without walking
        // every accessibility node. Require role boundaries, never read a whole page.
        internal static Snapshot ParseDocument(string visible, string window) {
            var lines = visible.Split(new [] {'\r','\n'}, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            int start = -1;
            string user = null;
            for (int i = 0; i < lines.Length; i++) {
                string line = lines[i];
                if (Regex.IsMatch(line, @"^(You said|You|User):?$", RegexOptions.IgnoreCase)) {
                    user = i + 1 < lines.Length ? lines[i+1] : null;
                    start = -1;
                } else if (Regex.IsMatch(line, @"^(Assistant|ChatGPT|Codex)( said)?:?$", RegexOptions.IgnoreCase)) {
                    start = -1; user = null;
                } else if (Regex.IsMatch(line, @"^Dot( said)?:?$", RegexOptions.IgnoreCase) && user != null) {
                    if (line == user) return null;
                    start = i + 1;
                }
            }
            if (start < 0 || start >= lines.Length) return null;
            var body = new List<string>();
            bool footer = false, generating = false;
            for (int i = start; i < lines.Length; i++) {
                string line = lines[i];
                if (Regex.IsMatch(line, @"^(Copy (response|answer|message)|Good response|Bad response|Regenerate response|Read aloud)$", RegexOptions.IgnoreCase)) {
                    footer = true; break;
                }
                if (Regex.IsMatch(line, @"^Stop (generating|response|streaming)$", RegexOptions.IgnoreCase)) {
                    generating = true; break;
                }
                if (Regex.IsMatch(line, @"^(Copy|Stop|Send|Ask anything|Message Dot|Ask Dot|ChatGPT can make mistakes.*)$", RegexOptions.IgnoreCase)) break;
                body.Add(line);
            }
            if (body.Count == 0 || (!footer && !generating)) return null;
            return new Snapshot { Context=window, Key="document:" + user.GetHashCode(), IsDot=true,
                Text=String.Join("\n",body), Route="document", Busy=generating, AnswerActions=footer,
                Status="Watching the latest visible Dot reply." };
        }
        static Snapshot ReadDocument(AutomationElement window, string current, out string reason) {
            reason = "no-document";
            var docs = window.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
            Snapshot answer = null;
            for (int i=0; i<Math.Min(4,docs.Count); i++) {
                var doc = docs[i];
                if (doc.Current.IsOffscreen || doc.Current.IsPassword) continue;
                object pattern;
                reason = "no-text-pattern";
                if (!doc.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) continue;
                reason = "no-visible-turn";
                foreach (var range in ((TextPattern)pattern).GetVisibleRanges()) {
                    string visible = range.GetText(32769);
                    if (visible.Length > 32768) continue;
                    var match = ParseDocument(visible,current);
                    if (match == null) continue;
                    if (answer != null && answer.Text != match.Text) { reason="ambiguous"; return null; }
                    answer = match;
                }
            }
            if (answer == null) return null;
            using (Request(TreeScope.Element).Activate()) {
                var buttons = window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                foreach (AutomationElement button in buttons) {
                    string label = (button.Cached.Name ?? "").Trim();
                    if (Regex.IsMatch(label, @"^Stop (generating|response|streaming)$", RegexOptions.IgnoreCase)) answer.Busy = true;
                }
            }
            return answer;
        }
        internal static string DocumentStatus = "inactive";
        static AutomationElement target;
        static Snapshot previous;
        internal static void ForgetAnswer() { target = null; previous = null; }
        internal static Snapshot RefreshGroup(AccessibleNode group, string window, Snapshot prior) {
            if (prior == null || prior.Context != window || !prior.IsDot) return null;
            var live = AnswerSelector.Select(group, window);
            if (live.IsDot && live.Text.Length > 0 && live.Key == prior.Key) return live;
            // Only recover from the same live message group. Never play the
            // saved fragment by itself, or concatenate unrelated sibling text.
            if (prior.Text.Length < 12 || live.IsDot) return null;
            var parts = AnswerSelector.Texts(group).ToArray();
            string fresh = live.Text;
            if (!fresh.StartsWith(prior.Text, StringComparison.Ordinal)) {
                // A stale earlier message may be the only labelled item left.
                // Match a unique live text node within this cached group only.
                var matches = parts.Where(p => p.Trim().StartsWith(prior.Text, StringComparison.Ordinal)).Take(2).ToArray();
                if (matches.Length != 1) return null;
                fresh = matches[0].Trim();
            }
            if (!fresh.StartsWith(prior.Text, StringComparison.Ordinal)) return null;
            live.Text = fresh;
            live.Key = prior.Key;
            live.IsDot = live.Recovered = true;
            return live;
        }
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
            DocumentStatus = "inactive";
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
                var direct = ReadDocument(window, current, out DocumentStatus);
                if (direct != null) {
                    DocumentStatus = "matched";
                    ForgetAnswer();
                    return GetForegroundWindow() == hwnd ? direct : new Snapshot();
                }
            } catch (Exception e) { DocumentStatus = e.GetType().Name; }
            try {
                int budget = 2000;
                if (target != null && current == context && DateTime.UtcNow < expires) {
                    Snapshot answer = null;
                    try {
                        var group = Cached(target.GetUpdatedCache(Request(TreeScope.Subtree)), ref budget, 0);
                        answer = RefreshGroup(group, current, previous);
                    } catch (ElementNotAvailableException) { /* Reacquire through the full cached tree below. */ }
                    if (answer != null && GetForegroundWindow() == hwnd) {
                        // The generation button can live outside the answer group.
                        using (Request(TreeScope.Element).Activate()) {
                            var buttons = window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                            foreach (AutomationElement button in buttons) {
                                string label = (button.Cached.Name ?? "").Trim();
                                if (Regex.IsMatch(label, @"^Stop (generating|response|streaming)$", RegexOptions.IgnoreCase)) {
                                    answer.Busy = true; answer.PlainStopOnly = false; break;
                                }
                                if (!answer.Busy && label.Equals("Stop", StringComparison.OrdinalIgnoreCase))
                                    answer.Busy = answer.PlainStopOnly = true;
                            }
                        }
                        answer.Targeted = true;
                        // Refresh the whole turn if the cached subtree omits its footer.
                        if (answer.Recovered || answer.AnswerActions || !answer.PlainStopOnly) {
                            previous = answer;
                            return GetForegroundWindow() == hwnd ? answer : new Snapshot();
                        }
                    }
                }
                target = null;
                budget = 2000;
                var tree = Cached(window.GetUpdatedCache(Request(TreeScope.Subtree)), ref budget, 0);
                var result = AnswerSelector.Select(tree, current);
                if (!result.IsDot && previous != null && context == current && DateTime.UtcNow < expires) {
                    var replacement = FindAnswerGroup(tree, previous.Key);
                    if (replacement != null && replacement != tree) {
                        var resumed = RefreshGroup(replacement, current, previous);
                        if (resumed != null) {
                            resumed.Busy = result.Busy;
                            resumed.PlainStopOnly = result.PlainStopOnly;
                            result = resumed;
                        }
                    }
                }
                if (result.IsDot && result.Text.Length > 0) {
                    var group = FindAnswerGroup(tree, result.Key);
                    if (group != null && group != tree && AnswerSelector.Select(group, current).Text == result.Text) {
                        target = group.Element;
                        previous = result;
                        context = current;
                        expires = DateTime.UtcNow.AddSeconds(4);
                    }
                }
                return GetForegroundWindow() == hwnd ? result : new Snapshot();
            } catch (Exception) { target = null; } // Older providers may lack cache support.
            watch.Restart();
            AccessibleNode root = ReadNode(window, watch, ref count, 0);
            if (count >= 2000 || watch.ElapsedMilliseconds > 1500)
                return new Snapshot { Route="tree-limit", Status = "Accessibility tree too large. Use Read clipboard." };
            return GetForegroundWindow() == hwnd ? AnswerSelector.Select(root, pid + ":" + hwnd + ":" + root.Name) : new Snapshot();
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
            fastStart.Text = "Fast start (1 second pause; may read unfinished answers)";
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
                snapshot.FastStart = fastStart.Checked;
                status.Text = snapshot.Status;
                Snapshot ready = tracker.Observe(snapshot, DateTime.UtcNow);
                if (ready != null || (!tracker.Pending(snapshot) && !(snapshot.Busy && snapshot.IsDot))) AccessibilityReader.ForgetAnswer();
                LogTiming(new { stage = "detection", route = snapshot.Route, document = AccessibilityReader.DocumentStatus, actions = snapshot.AnswerActions, plainStop = snapshot.PlainStopOnly, recovered = snapshot.Recovered, milliseconds = detectionMs, targeted = snapshot.Targeted, busy = snapshot.Busy, dot = snapshot.IsDot, fast = snapshot.FastStart, characters = snapshot.Text.Length, ready = ready != null });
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
                if (File.Exists(path) && new FileInfo(path).Length > 1048576) {
                    File.Copy(path, path + ".previous", true);
                    File.WriteAllText(path, "");
                }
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
                var oldTurn = new AccessibleNode { Id="assistant-old", Key="old", Children=new List<AccessibleNode> {
                    new AccessibleNode { Kind="Text", Name=new string('o',398) } } };
                var dotRole = new AccessibleNode { Kind="Text", Name="Dot said:", Key="new" };
                var replyNode = new AccessibleNode { Kind="Text", Name=new string('d',173) };
                var mixed = new AccessibleNode { Children=new List<AccessibleNode> { oldTurn, dotRole, replyNode } };
                var first = AnswerSelector.Select(mixed,"mixed");
                Check(first.IsDot && first.Key=="new" && first.Text==replyNode.Name, "never combine older body and newer Dot label");
                mixed.Children.Remove(dotRole);
                replyNode.Name += " continued";
                var continued = AccessibilityReader.RefreshGroup(mixed,"mixed",first);
                Check(continued != null && continued.Recovered && continued.Text==replyNode.Name, "recover live reply beside stale 398 character container");
                mixed.Children.Remove(replyNode);
                Check(AccessibilityReader.RefreshGroup(mixed,"mixed",first)==null,"reject unrelated older body");
                mixed.Children.Add(new AccessibleNode { Kind="Text", Name="You said:" });
                Check(AnswerSelector.Select(mixed,"mixed").Text=="","no stale assistant reply after user turn");
                DateTime t = DateTime.UtcNow;
                string docHistory = "You said:\nFirst\nDot said:\nOld answer\nCopy response\nYou said:\nSecond\n";
                var documentTracker = new CompletionTracker();
                var streamingDoc = AccessibilityReader.ParseDocument(docHistory + "Dot\nPart\nStop generating", "test");
                Check(streamingDoc != null && streamingDoc.Busy && streamingDoc.Text=="Part", "document streaming");
                documentTracker.Observe(streamingDoc,t);
                var finalDoc = AccessibilityReader.ParseDocument(docHistory + "Dot\nPart one\nPart two\nGood response\nMessage Dot\nDraft", "test");
                Check(finalDoc.AnswerActions && finalDoc.Text=="Part one\nPart two", "document latest turn excludes history and controls");
                Check(documentTracker.Observe(finalDoc,t.AddSeconds(1))==null && documentTracker.Observe(finalDoc,t.AddSeconds(1.5))!=null, "document completion");
                documentTracker.Acknowledge(finalDoc);
                Check(documentTracker.Observe(finalDoc,t.AddSeconds(2))==null, "document once");
                Check(AccessibilityReader.ParseDocument(docHistory,"test")==null, "unanswered turn");
                Check(AccessibilityReader.ParseDocument("Dot\nSidebar text","test")==null, "reject isolated sidebar label");
                Check(AccessibilityReader.ParseDocument(docHistory+"Dot\nReply\nUnmarked draft","test")==null, "reject unbounded document text");
                var nested = new AccessibleNode { Children=new List<AccessibleNode> {
                    new AccessibleNode { Children=new List<AccessibleNode> { dotRole } },
                    new AccessibleNode { Children=new List<AccessibleNode> { replyNode } },
                    new AccessibleNode { Kind="Button", Name="Copy response" } } };
                Check(AnswerSelector.Select(nested,"nested").Text==replyNode.Name, "wrapped heading with footer");
                nested.Children.Insert(1,new AccessibleNode { Kind="Edit", Name="private draft" });
                Check(AnswerSelector.Select(nested,"nested").Text=="", "never cross composer");
                var footerTracker = new CompletionTracker();
                var stopButton = new AccessibleNode { Kind="Button", Name="Stop" };
                var actionsTree = new AccessibleNode { Children=new List<AccessibleNode> {
                    new AccessibleNode { Kind="Button", Name="Copy response" }, dotRole, replyNode, stopButton } };
                var baseline = AnswerSelector.Select(actionsTree,"footer");
                Check(!baseline.AnswerActions, "ignore older action row");
                footerTracker.Observe(baseline,t);
                replyNode.Name = "New reply";
                footerTracker.Observe(AnswerSelector.Select(actionsTree,"footer"),t.AddSeconds(1));
                actionsTree.Children.Add(new AccessibleNode { Kind="Button", Name="Copy code" });
                Check(!AnswerSelector.Select(actionsTree,"footer").AnswerActions, "ignore code actions");
                actionsTree.Children.Add(new AccessibleNode { Kind="Button", Name="Good response" });
                dotRole.Name = "Assistant";
                var labelled = AnswerSelector.Select(actionsTree,"footer");
                Check(labelled.AnswerActions && footerTracker.Observe(labelled,t.AddSeconds(1.5)) != null, "footer beats unrelated Stop without Dot heading");
                stopButton.Name = "Stop generating";
                Check(footerTracker.Observe(AnswerSelector.Select(actionsTree,"footer"),t.AddSeconds(3)) == null, "explicit generation beats footer");
                stopButton.Name = "Stop";
                dotRole.Name = "Dot said:";
                actionsTree.Children.RemoveAt(actionsTree.Children.Count-1);
                replyNode.Name = "New reply still growing";
                footerTracker.Observe(AnswerSelector.Select(actionsTree,"footer"),t.AddSeconds(4));
                var stable = AnswerSelector.Select(actionsTree,"footer");
                Check(footerTracker.Observe(stable,t.AddSeconds(5)) == null && footerTracker.Observe(stable,t.AddSeconds(7)) != null, "plain Stop cannot block stable Dot forever");
                var follow = new CompletionTracker();
                string body = new string('a', 84) + new string('b', 18) + " finished";
                Func<int, Snapshot> sample = length => new Snapshot { Context="same", Key="node"+length,
                    IsDot=length==84, Text=body.Substring(0,length), Busy=true, PlainStopOnly=true, FastStart=true };
                follow.Observe(sample(84), t);
                var next = sample(102);
                Check(follow.Observe(next,t.AddMilliseconds(505)) == null && next.Recovered, "recover replaced node");
                Check(follow.Observe(sample(111),t.AddMilliseconds(1502)) == null, "settle new text");
                var spoken = follow.Observe(sample(111),t.AddSeconds(3));
                Check(spoken != null && spoken.Text == body, "read final live reply");
                follow.Acknowledge(spoken);
                Check(follow.Observe(sample(111),t.AddSeconds(4)) == null, "no duplicate");
                var guarded = sample(111); guarded.PlainStopOnly=false;
                Check(follow.Observe(guarded,t.AddSeconds(5)) == null && guarded.Busy, "explicit generation blocks");
                var other = sample(111); other.Context="different";
                follow.Observe(other,t.AddSeconds(6));
                Check(!other.Recovered, "no cross-context continuation");
                follow.Observe(sample(84),t.AddSeconds(7));
                var unrelated = sample(102); unrelated.Text=new string('z',102);
                follow.Observe(unrelated,t.AddSeconds(8));
                Check(!unrelated.Recovered, "reject unrelated text of expected length");
                var saved = new Snapshot { Context="chat", Key="dot", IsDot=true, Text=new string('a',87) };
                var groupTest = new AccessibleNode { Kind="Text", Name=saved.Text + new string('b',22) };
                var refreshed = AccessibilityReader.RefreshGroup(groupTest,"chat",saved);
                Check(refreshed != null && refreshed.Text.Length == 109 && refreshed.Key == saved.Key, "live growth after heading loss");
                Check(AccessibilityReader.RefreshGroup(groupTest,"other",saved) == null, "no cross-window recovery");
                groupTest.Name = new string('c',109);
                Check(AccessibilityReader.RefreshGroup(groupTest,"chat",saved) == null, "reject unrelated text");
                groupTest.Name = "";
                Check(AccessibilityReader.RefreshGroup(groupTest,"chat",saved) == null, "never speak stale partial text");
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
                tree.Children.Clear(); tree.Children.Add(new AccessibleNode { Kind = "Text", Name = "Unlabelled text" });
                Check(AnswerSelector.Select(tree, "window").Text == "", "fail closed without assistant marker");
                Console.WriteLine("Companion fixture tests passed."); return 0;
            } catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        }
    }
}
