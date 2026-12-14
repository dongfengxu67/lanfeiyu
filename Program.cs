using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Media;
using System.Reflection;
using System.Threading;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace BlueFlyingFishSimple
{
    static class Program
    {
        static Mutex singleInstanceMutex;
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // Single instance per Windows user/session: recovery records are
            // shared, so acquire the mutex BEFORE MainForm reads them.
            // Old versions (<=2.3) do not take this mutex; running one beside
            // 2.4 is still a risk, so the message tells the user to close it.
            bool createdNew;
            singleInstanceMutex = new Mutex(true,
                "Local\\BlueFlyingFishSimple.Label.SingleInstance", out createdNew);
            bool acquired = createdNew;
            if (!acquired)
            {
                try { acquired = singleInstanceMutex.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
            }
            if (!acquired)
            {
                MessageBox.Show("蓝飞鱼水质人工标注已经在运行，不能同时打开第二个。\n"
                    + "如果开着的是旧版（2.3及以前），请先关闭旧版再打开2.4，"
                    + "避免两边同时改恢复记录。", "已在运行");
                singleInstanceMutex.Dispose();
                return;
            }
            try
            {
                MainForm form = new MainForm(args);
                if (!form.LoginAtStartup()) { form.Dispose(); return; } // must log in first
                Application.Run(form);
            }
            finally
            {
                try { singleInstanceMutex.ReleaseMutex(); } catch { }
                singleInstanceMutex.Dispose();
            }
        }
    }

    public class PhotoEntry
    {
        public string Path;
        public bool Saved;
        public bool Deleted;
        public bool LegacyBlack;
        public int LegacyBlackValue;
        public bool NeedsCheck; // ambiguous/invalid label or unreadable: not counted as done
        public PhotoEntry(string p) { Path = p; Saved = false; Deleted = false; }
    }

    public class DeletedRecord
    {
        public PhotoEntry Entry;
        public string OriginalPath;
        public string TrashPath;
        public int Index;
        public string State; // "pending" = journaled before move, "done" = move finished
    }

    public class MainForm : Form
    {
        static readonly Color Bg = Color.FromArgb(30, 30, 36);
        static readonly Color PanelBg = Color.FromArgb(38, 38, 46);
        static readonly Color Accent = Color.FromArgb(30, 120, 220);
        static readonly Color Red = Color.FromArgb(200, 40, 40);
        static readonly string[] Dims = { "清澈", "发绿", "发黄", "颗粒", "综合" };
        // Cached fonts: reused instead of allocating a new Font on every refresh (GDI handle leak).
        static readonly Font ScoreFont = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold);
        static readonly Font ScoreFontBig = new Font("Microsoft YaHei UI", 18f, FontStyle.Bold);
        static readonly Font NavFont = new Font("Microsoft YaHei UI", 12f);
        static readonly Font NavFontBold = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);

        List<PhotoEntry> entries = new List<PhotoEntry>();
        Stack<DeletedRecord> deletedStack = new Stack<DeletedRecord>();
        List<DeletedRecord> recoveryRecords = new List<DeletedRecord>();
        bool loadFailed = false;
        string loadError = "";
        Icon ownIcon;
        Label errorLabel;
        int currentIndex = -1;
        string userName = "";
        string lastUser = "XU";
        bool soundOn = true;

        ImageCanvas canvas;
        Panel progressTrack;
        Panel progressFill;
        Label progressLabel;
        Label userLabel;
        Label statusLabel;
        Button nextButton;
        Button soundButton;
        Label[] dimLabels = new Label[5];
        int[] scoreValues = new int[5];
        Button[][] scoreButtons = new Button[5][];

        public MainForm(string[] args)
        {
            Text = "蓝飞鱼水质人工标注 2.4";
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Width = Math.Min(1280, wa.Width);
            Height = Math.Min(800, wa.Height);
            MinimumSize = new Size(Math.Min(760, wa.Width), Math.Min(480, wa.Height));
            BackColor = Bg;
            ForeColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 10f);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;
            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Left) MovePhoto(-1);
                else if (e.KeyCode == Keys.Right) { if (!IsExitMode()) OnNextClicked(); } // right arrow never exits
                else if (e.KeyCode == Keys.Enter) SaveCurrent();
                else if (e.KeyCode == Keys.Delete) DeleteCurrent();
                else if (e.KeyCode == Keys.F9 || (e.Control && e.KeyCode == Keys.Z)) UndoDelete();
                else if (e.KeyCode == Keys.F5) RetryLoad();
            };
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png"))
                {
                    if (s != null)
                    {
                        using (Bitmap bmp = new Bitmap(s))
                        {
                            IntPtr h = bmp.GetHicon();
                            try { ownIcon = (Icon)Icon.FromHandle(h).Clone(); Icon = ownIcon; }
                            finally { DestroyIcon(h); }
                        }
                    }
                }
            }
            catch { }

            LoadSettings();
            LoadRecoveryRecords();
            BuildMenu();
            BuildLayout();
            UpdateProgress();
            UpdateNextButton();
            SetStatus("先从「开始」导入文件或文件夹");
            if (args != null && args.Length > 0 && Directory.Exists(args[0]))
            {
                ImportFolderPath(args[0]);
            }
        }

        // ---------- settings (sound on/off persisted) ----------
        string SettingsPath()
        {
            string dir = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData), "BlueFlyingFishSimple");
            return Path.Combine(dir, "settings.txt");
        }

        // One username rule everywhere: login, settings, filename parsing.
        // Letters/digits/Han only (1-20 chars). This rejects '=', control
        // characters, whitespace and every Windows-illegal filename character,
        // plus the scoring keywords so a suffix can never be mis-parsed.
        static bool IsValidUserName(string v)
        {
            if (string.IsNullOrEmpty(v) || v.Length > 20) return false;
            if (Regex.IsMatch(v, "清澈|发绿|发黄|发黑|颗粒|综合")) return false;
            foreach (char c in v)
                if (!char.IsLetterOrDigit(c)) return false;
            return true;
        }

        void LoadSettings()
        {
            try
            {
                string p = SettingsPath();
                if (File.Exists(p))
                {
                    foreach (string line in File.ReadAllLines(p))
                    {
                        string[] kv = line.Split(new char[] { '=' }, 2);
                        if (kv.Length == 2 && kv[0].Trim() == "sound")
                            soundOn = kv[1].Trim() != "0";
                        else if (kv.Length == 2 && kv[0].Trim() == "user"
                            && IsValidUserName(kv[1].Trim()))
                            lastUser = kv[1].Trim();
                        // Invalid stored user: fall back to default, never rewrite history.
                    }
                }
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                string p = SettingsPath();
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllText(p, "sound=" + (soundOn ? "1" : "0") + "\r\nuser=" + lastUser + "\r\n");
            }
            catch { }
        }

        // Cute soft tones generated in memory (no audio files, no harsh system sounds).
        // Score buttons 1-5 play a short pentatonic "pop": pitch rises with the grade.
        static readonly double[] ScoreFreq = { 784.0, 880.0, 988.0, 1175.0, 1319.0 }; // G5 A5 B5 D6 E6
        List<MemoryStream> toneStreams = new List<MemoryStream>();
        SoundPlayer[] scorePlayers;
        SoundPlayer warnPlayer;
        SoundPlayer errorPlayer;

        SoundPlayer MakeTone(double freq, int ms, double volume)
        {
            int rate = 22050;
            int samples = rate * ms / 1000;
            MemoryStream ms2 = new MemoryStream();
            BinaryWriter w = new BinaryWriter(ms2);
            int dataBytes = samples * 2;
            w.Write(new char[] { 'R', 'I', 'F', 'F' });
            w.Write(36 + dataBytes);
            w.Write(new char[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
            w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write(new char[] { 'd', 'a', 't', 'a' });
            w.Write(dataBytes);
            for (int i = 0; i < samples; i++)
            {
                double t = (double)i / rate;
                double env = Math.Exp(-t * 45.0);            // fast decay = soft pop, not a beep
                double v = Math.Sin(2 * Math.PI * freq * t) * env * volume;
                w.Write((short)(v * 32767));
            }
            w.Flush();
            ms2.Position = 0;
            toneStreams.Add(ms2);
            return new SoundPlayer(ms2); // stream kept alive, disposed on close
        }

        void EnsurePlayers()
        {
            if (scorePlayers != null) return;
            scorePlayers = new SoundPlayer[5];
            for (int i = 0; i < 5; i++) scorePlayers[i] = MakeTone(ScoreFreq[i], 90, 0.22);
            warnPlayer = MakeTone(392.0, 110, 0.18);   // gentle low note: incomplete / warning
            errorPlayer = MakeTone(330.0, 140, 0.18);  // gentle lower note: error
        }

        void PlayScoreTone(int value)
        {
            if (!soundOn || value < 1 || value > 5) return;
            try { EnsurePlayers(); scorePlayers[value - 1].Play(); }
            catch { }
        }

        // kind: 1 = warning/incomplete, 2 = error. Success/save is intentionally silent.
        void PlaySound(int kind)
        {
            if (!soundOn) return;
            try
            {
                EnsurePlayers();
                if (kind == 1) warnPlayer.Play();
                else if (kind == 2) errorPlayer.Play();
            }
            catch { }
        }

        void BuildMenu()
        {
            MenuStrip menu = new MenuStrip();
            menu.BackColor = PanelBg;
            menu.ForeColor = Color.White;
            menu.Renderer = new DarkMenuRenderer();

            ToolStripMenuItem start = MakeMenu("开始");
            start.DropDownItems.Add(Item("登录用户", delegate { Login(false); }));
            start.DropDownItems.Add(Item("退出用户", delegate { userName = ""; RefreshUser(); if (!Login(false)) Close(); }));
            start.DropDownItems.Add(new ToolStripSeparator());
            start.DropDownItems.Add(Item("导入文件", delegate { ImportFiles(); }));
            start.DropDownItems.Add(Item("导入文件夹", delegate { ImportFolder(); }));
            start.DropDownItems.Add(new ToolStripSeparator());
            start.DropDownItems.Add(Item("退出软件", delegate { Close(); }));

            ToolStripMenuItem edit = MakeMenu("编辑");
            edit.DropDownItems.Add(Item("上一张", delegate { MovePhoto(-1); }));
            edit.DropDownItems.Add(Item("下一张", delegate { OnNextClicked(); }));
            edit.DropDownItems.Add(new ToolStripSeparator());
            edit.DropDownItems.Add(Item("删除图片", delegate { DeleteCurrent(); }));
            edit.DropDownItems.Add(Item("撤销删除", delegate { UndoDelete(); }));
            edit.DropDownItems.Add(Item("重新打开当前图片", delegate { RetryLoad(); }));

            menu.Items.AddRange(new ToolStripItem[] { start, edit });
            MainMenuStrip = menu;
            Controls.Add(menu);
        }

        ToolStripMenuItem MakeMenu(string text)
        {
            ToolStripMenuItem m = new ToolStripMenuItem(text);
            m.ForeColor = Color.White;
            return m;
        }

        ToolStripMenuItem Item(string text, EventHandler handler)
        {
            ToolStripMenuItem i = new ToolStripMenuItem(text);
            i.ForeColor = Color.White;
            i.BackColor = PanelBg;
            i.Click += handler;
            return i;
        }

        void BuildLayout()
        {
            Panel top = new Panel();
            top.Dock = DockStyle.Top; top.Height = 52; top.BackColor = PanelBg;
            Label title = new Label();
            title.Text = "蓝飞鱼水质人工标注 2.4";
            title.Font = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold);
            title.Location = new Point(16, 10); title.AutoSize = true;
            userLabel = new Label();
            userLabel.Dock = DockStyle.Right; userLabel.Width = 180;
            userLabel.TextAlign = ContentAlignment.MiddleRight;
            userLabel.Font = new Font("Microsoft YaHei UI", 12f);
            soundButton = new Button();
            soundButton.Dock = DockStyle.Right; soundButton.Width = 110;
            soundButton.FlatStyle = FlatStyle.Flat;
            soundButton.FlatAppearance.BorderSize = 1;
            soundButton.FlatAppearance.BorderColor = Color.FromArgb(90, 90, 105);
            soundButton.BackColor = Color.FromArgb(52, 52, 62);
            soundButton.ForeColor = Color.White;
            soundButton.Font = new Font("Microsoft YaHei UI", 11f);
            soundButton.AccessibleRole = AccessibleRole.PushButton;
            soundButton.Click += delegate
            {
                soundOn = !soundOn;
                SaveSettings();
                RefreshSoundButton();
                if (soundOn) PlayScoreTone(3);
                SetStatus(soundOn ? "提示音已打开" : "提示音已关闭");
            };
            top.Controls.Add(title); top.Controls.Add(userLabel); top.Controls.Add(soundButton);
            Controls.Add(top);
            RefreshUser();
            RefreshSoundButton();

            statusLabel = new Label();
            statusLabel.Dock = DockStyle.Bottom; statusLabel.Height = 26;
            statusLabel.BackColor = PanelBg; statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            Controls.Add(statusLabel);
            errorLabel = new Label();
            errorLabel.Dock = DockStyle.Bottom; errorLabel.Height = 30;
            errorLabel.BackColor = Color.FromArgb(120, 25, 25);
            errorLabel.ForeColor = Color.White;
            errorLabel.TextAlign = ContentAlignment.MiddleLeft;
            errorLabel.Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
            errorLabel.Visible = false;
            Controls.Add(errorLabel);

            // Right scoring panel with AutoScroll so small screens can reach every button.
            Panel right = new Panel();
            right.Dock = DockStyle.Right; right.Width = 320; right.BackColor = PanelBg;
            right.AutoScroll = true;
            int y = 14;
            for (int d = 0; d < 5; d++)
            {
                Label lab = new Label();
                lab.Text = Dims[d];
                lab.Font = new Font("Microsoft YaHei UI", 20f, FontStyle.Bold);
                lab.ForeColor = Color.FromArgb(120, 200, 255);
                lab.Location = new Point(0, y); lab.Width = 300; lab.Height = 36;
                lab.TextAlign = ContentAlignment.MiddleCenter;
                dimLabels[d] = lab;
                right.Controls.Add(lab);
                y += 42;

                scoreButtons[d] = new Button[5];
                for (int n = 1; n <= 5; n++)
                {
                    Button b = new Button();
                    b.Text = n.ToString();
                    b.Size = new Size(52, 44);
                    b.Location = new Point(16 + (n - 1) * 58, y);
                    b.FlatStyle = FlatStyle.Flat;
                    b.FlatAppearance.BorderColor = Color.FromArgb(90, 90, 105);
                    b.FlatAppearance.BorderSize = 1;
                    b.BackColor = Color.FromArgb(52, 52, 62);
                    b.ForeColor = Color.White;
                    b.Font = ScoreFont;
                    b.AccessibleRole = AccessibleRole.PushButton;
                    int dim2 = d; int val = n;
                    b.Click += delegate { SetScore(dim2, val, true); };
                    b.MouseEnter += delegate { b.Focus(); };
                    b.MouseWheel += delegate(object sender, MouseEventArgs e)
                    {
                        int v = scoreValues[dim2];
                        if (v == 0) v = 3;
                        v += e.Delta > 0 ? 1 : -1;
                        if (v < 1) v = 1; if (v > 5) v = 5;
                        SetScore(dim2, v, false);
                    };
                    scoreButtons[d][n - 1] = b;
                    right.Controls.Add(b);
                }
                y += 62;
            }

            Button save = new Button();
            save.Text = "保 存";
            save.Size = new Size(288, 54);
            save.Location = new Point(16, y + 4);
            save.FlatStyle = FlatStyle.Flat;
            save.FlatAppearance.BorderSize = 0;
            save.BackColor = Red;
            save.ForeColor = Color.White;
            save.Font = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold);
            save.AccessibleRole = AccessibleRole.PushButton;
            save.Click += delegate { SaveCurrent(); };
            right.Controls.Add(save);

            Button prev = new Button();
            prev.Text = "上一张"; prev.Size = new Size(140, 44);
            prev.Location = new Point(16, y + 70);
            prev.FlatStyle = FlatStyle.Flat; prev.BackColor = Color.FromArgb(52, 52, 62);
            prev.ForeColor = Color.White; prev.Font = new Font("Microsoft YaHei UI", 12f);
            prev.AccessibleRole = AccessibleRole.PushButton;
            prev.Click += delegate { MovePhoto(-1); };
            right.Controls.Add(prev);
            nextButton = new Button();
            nextButton.Text = "下一张"; nextButton.Size = new Size(140, 44);
            nextButton.Location = new Point(164, y + 70);
            nextButton.FlatStyle = FlatStyle.Flat; nextButton.BackColor = Color.FromArgb(52, 52, 62);
            nextButton.ForeColor = Color.White; nextButton.Font = new Font("Microsoft YaHei UI", 12f);
            nextButton.AccessibleRole = AccessibleRole.PushButton;
            nextButton.Click += delegate { OnNextClicked(); };
            right.Controls.Add(nextButton);
            Button retry = new Button();
            retry.Text = "重新打开图片"; retry.Size = new Size(288, 40);
            retry.Location = new Point(16, y + 122);
            retry.FlatStyle = FlatStyle.Flat; retry.BackColor = Color.FromArgb(52, 52, 62);
            retry.ForeColor = Color.White; retry.Font = NavFont;
            retry.AccessibleRole = AccessibleRole.PushButton;
            retry.Click += delegate { RetryLoad(); };
            right.Controls.Add(retry);
            Controls.Add(right);

            Panel center = new Panel();
            center.Dock = DockStyle.Fill; center.BackColor = Bg;
            canvas = new ImageCanvas();
            canvas.Dock = DockStyle.Fill;
            progressTrack = new Panel();
            progressTrack.Dock = DockStyle.Bottom; progressTrack.Height = 6;
            progressTrack.BackColor = Color.FromArgb(55, 55, 66);
            progressFill = new Panel();
            progressFill.Dock = DockStyle.Left; progressFill.Width = 0;
            progressFill.BackColor = Accent;
            progressTrack.Controls.Add(progressFill);
            progressLabel = new Label();
            progressLabel.Dock = DockStyle.Bottom; progressLabel.Height = 22;
            progressLabel.TextAlign = ContentAlignment.MiddleRight;
            progressLabel.ForeColor = Color.FromArgb(170, 200, 240);
            center.Controls.Add(canvas);
            center.Controls.Add(progressTrack);
            center.Controls.Add(progressLabel);
            Controls.Add(center);
            center.BringToFront();
        }

        void RefreshSoundButton()
        {
            soundButton.Text = soundOn ? "提示音：开" : "提示音：关";
            soundButton.ForeColor = soundOn ? Color.White : Color.FromArgb(150, 150, 160);
        }

        void RefreshUser()
        {
            userLabel.Text = userName == "" ? "未登录" : "用户：" + userName + "  ";
        }

        void SetStatus(string text) { statusLabel.Text = "  " + text; }

        public bool LoginAtStartup() { return Login(true); }

        bool Login(bool startup)
        {
            bool ok2 = false;
            using (Form dlg = new Form())
            {
                dlg.Text = startup ? "登录 - 蓝飞鱼水质人工标注 2.4" : "登录用户";
                dlg.Width = 320; dlg.Height = 170;
                dlg.StartPosition = startup ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
                dlg.BackColor = PanelBg; dlg.ForeColor = Color.White;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false; dlg.MinimizeBox = false;
                Label lab = new Label();
                lab.Text = "用户名（可输入汉字，如 许东峰）";
                lab.Location = new Point(16, 14); lab.AutoSize = true;
                TextBox box = new TextBox();
                box.Text = userName == "" ? lastUser : userName;
                box.Location = new Point(16, 42); box.Width = 270;
                box.Font = new Font("Microsoft YaHei UI", 14f);
                box.SelectAll();
                Button ok = new Button();
                ok.Text = "登录"; ok.Location = new Point(196, 88); ok.Size = new Size(90, 36);
                ok.BackColor = Accent; ok.ForeColor = Color.White; ok.FlatStyle = FlatStyle.Flat;
                ok.Click += delegate
                {
                    string v = box.Text.Trim();
                    if (!IsValidUserName(v))
                    { MessageBox.Show("用户名只能用汉字/字母/数字（1-20字），不能带空格、等号、符号，也不能含清澈/发绿/发黄/发黑/颗粒/综合"); return; }
                    userName = v; lastUser = v; SaveSettings();
                    if (userLabel != null) RefreshUser();
                    if (statusLabel != null) SetStatus("已登录：" + v);
                    if (currentIndex >= 0 && canvas != null) ShowPhoto(currentIndex);
                    ok2 = true;
                    dlg.Close();
                };
                Button cancel = new Button();
                cancel.Text = "取消"; cancel.Location = new Point(100, 88); cancel.Size = new Size(90, 36);
                cancel.BackColor = Color.FromArgb(52, 52, 62); cancel.ForeColor = Color.White;
                cancel.FlatStyle = FlatStyle.Flat;
                cancel.Click += delegate { dlg.Close(); };
                dlg.Controls.Add(lab); dlg.Controls.Add(box); dlg.Controls.Add(ok); dlg.Controls.Add(cancel);
                dlg.AcceptButton = ok; dlg.CancelButton = cancel;
                if (startup) dlg.ShowDialog(); else dlg.ShowDialog(this);
            }
            return ok2;
        }

        void ImportFiles()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Multiselect = true;
                dlg.Filter = "图片|*.jpg;*.jpeg;*.png;*.bmp;*.gif";
                if (dlg.ShowDialog() == DialogResult.OK) AddFiles(dlg.FileNames);
            }
        }

        void ImportFolder()
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                if (dlg.ShowDialog() == DialogResult.OK) ImportFolderPath(dlg.SelectedPath);
            }
        }

        static bool IsQuarantinePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string[] parts = path.Split(new char[] { '\\', '/' });
            foreach (string part in parts)
                if (string.Equals(part, ".BlueFlyingFishQuarantine", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(part, "quarantine", StringComparison.OrdinalIgnoreCase)
                        && path.IndexOf("BlueFlyingFishSimple", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        void ImportFolderPath(string folder)
        {
            if (IsQuarantinePath(folder))
            {
                PlaySound(1);
                MessageBox.Show("这是删除隔离目录，不能导入标注。\n请导入照片文件夹。");
                return;
            }
            try
            {
                List<string> found = new List<string>();
                foreach (string ext in new[] { "*.jpg", "*.jpeg", "*.png", "*.bmp", "*.gif" })
                    found.AddRange(Directory.GetFiles(folder, ext, SearchOption.TopDirectoryOnly));
                string doneDir = Path.Combine(folder, "已标注");
                if (Directory.Exists(doneDir))
                    foreach (string ext in new[] { "*.jpg", "*.jpeg", "*.png", "*.bmp", "*.gif" })
                        found.AddRange(Directory.GetFiles(doneDir, ext, SearchOption.TopDirectoryOnly));
                found.Sort();
                AddFiles(found.ToArray());
            }
            catch (Exception ex)
            {
                PlaySound(2);
                MessageBox.Show("导入文件夹失败：" + ex.Message);
            }
        }

        void AddFiles(string[] paths)
        {
            int added = 0;
            foreach (string p in paths)
            {
                if (IsQuarantinePath(p)) continue; // never scan quarantine into the list
                bool exists = false;
                foreach (PhotoEntry e in entries)
                    if (string.Equals(e.Path, p, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
                if (!exists)
                {
                    PhotoEntry ne = new PhotoEntry(p);
                    int[] parsed = ParseScores(Path.GetFileNameWithoutExtension(p));
                    if (parsed != null) ne.Saved = true;
                    int legacyVal;
                    if (TryParseLegacyBlack(Path.GetFileNameWithoutExtension(p), out legacyVal))
                    { ne.LegacyBlack = true; ne.LegacyBlackValue = legacyVal; ne.Saved = false; }
                    else if (!ne.Saved && LooksLikeLabel(Path.GetFileNameWithoutExtension(p)))
                        ne.NeedsCheck = true; // ambiguous old filename: not counted as done
                    entries.Add(ne); added++;
                }
            }
            if (currentIndex < 0)
            {
                int first = NextVisibleIndex(-1, 1);
                if (first >= 0) ShowPhoto(first);
            }
            UpdateProgress();
            UpdateNextButton();
            SetStatus("已导入 " + added + " 张（只记路径，按需打开）");
        }

        int NextVisibleIndex(int from, int delta)
        {
            int i = from + delta;
            while (i >= 0 && i < entries.Count)
            {
                if (!entries[i].Deleted) return i;
                i += delta;
            }
            return -1;
        }

        int VisibleCount()
        {
            int n = 0;
            foreach (PhotoEntry e in entries) if (!e.Deleted) n++;
            return n;
        }

        int SavedVisibleCount()
        {
            int n = 0;
            foreach (PhotoEntry e in entries) if (!e.Deleted && e.Saved) n++;
            return n;
        }

        bool AllDone()
        {
            int vis = VisibleCount();
            return vis > 0 && SavedVisibleCount() == vis;
        }

        void ShowPhoto(int index)
        {
            if (index < 0 || index >= entries.Count || entries[index].Deleted) return;
            currentIndex = index;
            string err;
            loadFailed = !canvas.TryLoadImage(entries[index].Path, out err);
            loadError = loadFailed ? err : "";
            if (loadFailed)
            {
                // Counted as done at import but unreadable now: deduct immediately.
                if (entries[index].Saved)
                {
                    entries[index].Saved = false;
                    entries[index].NeedsCheck = true;
                    UpdateProgress();
                }
                PlaySound(2);
                canvas.ShowError("图片打开失败，不能评分保存\n" + Path.GetFileName(entries[index].Path)
                    + "\n" + err + "\n可点「重新打开图片」重试，或点「下一张」跳过");
                errorLabel.Text = "  图片打开失败，不能评分保存：" + Path.GetFileName(entries[index].Path) + "（" + err + "）";
                errorLabel.Visible = true;
            }
            else
            {
                canvas.ShowError(null); errorLabel.Visible = false;
                // Retry succeeded: if filename is strict-valid, restore done count
                // that was deducted when the photo previously failed to open.
                if (!entries[index].Saved && !entries[index].LegacyBlack
                    && ParseScores(Path.GetFileNameWithoutExtension(entries[index].Path)) != null)
                {
                    entries[index].Saved = true;
                    entries[index].NeedsCheck = false;
                    UpdateProgress();
                }
            }
            // Restore scores already in the filename (saved photos can be revisited / re-scored).
            // Legacy 发黑 is NEVER mapped to 发黄: other valid dims are kept, 发黄 stays blank.
            int[] parsed = ParseScores(Path.GetFileNameWithoutExtension(entries[index].Path));
            int[] partial = parsed == null ? ParseLegacyPartial(Path.GetFileNameWithoutExtension(entries[index].Path)) : null;
            for (int d = 0; d < 5; d++)
            {
                scoreValues[d] = parsed != null ? parsed[d] : (partial != null ? partial[d] : 0);
                RefreshButtons(d);
                dimLabels[d].ForeColor = (partial != null && d == 2)
                    ? Color.FromArgb(255, 170, 60) : Color.FromArgb(120, 200, 255);
            }
            int pos = 0;
            for (int i = 0; i <= index; i++) if (!entries[i].Deleted) pos++;
            SetStatus(pos + " / " + VisibleCount() + "  " + entries[index].Path
                + (entries[index].Saved ? "  （已标注，可改分再保存）" : "")
                + (entries[index].LegacyBlack ? "  （历史发黑" + entries[index].LegacyBlackValue + "不映射发黄，请重新评发黄）" : "")
                + (entries[index].NeedsCheck && !entries[index].LegacyBlack ? "  （待核对：标签不完整/异常或图片读不了，不计已完成）" : ""));
            UpdateNextButton();
        }

        // Strict full validation: complete five scores 1-5 AND a valid username
        // suffix at the very end of the name. Partial/ambiguous names do NOT count.
        int[] ParseScores(string baseName)
        {
            Match m = Regex.Match(baseName,
                @"清澈([1-5])发绿([1-5])发黄([1-5])颗粒([1-5])综合([1-5])(.+)$");
            if (!m.Success) return null;
            string user = m.Groups[6].Value;
            if (!IsValidUserName(user)) return null; // ambiguous: needs check, never auto-rewritten
            int[] s = new int[5];
            for (int d = 0; d < 5; d++) s[d] = int.Parse(m.Groups[d + 1].Value);
            return s;
        }

        // Looks like it carries a label but failed strict validation -> needs check.
        bool LooksLikeLabel(string baseName)
        {
            return Regex.IsMatch(baseName, @"清澈\S?发绿|发[黑黄]\d|颗粒\d综合");
        }

        bool TryParseLegacyBlack(string baseName, out int value)
        {
            value = 0;
            Match m = Regex.Match(baseName, @"清澈[1-5]发绿[1-5]发黑([1-5])颗粒[1-5]综合[1-5]");
            if (!m.Success) return false;
            value = int.Parse(m.Groups[1].Value);
            return true;
        }

        // Legacy 发黑 label: keep other valid dims, 发黄 (index 2) stays 0 = must re-score.
        int[] ParseLegacyPartial(string baseName)
        {
            Match m = Regex.Match(baseName, @"清澈([1-5])发绿([1-5])发黑[1-5]颗粒([1-5])综合([1-5])");
            if (!m.Success) return null;
            return new int[] { int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), 0,
                int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value) };
        }

        void RetryLoad()
        {
            if (currentIndex < 0) return;
            ShowPhoto(currentIndex);
            if (!loadFailed) SetStatus("图片已重新打开：" + Path.GetFileName(entries[currentIndex].Path));
        }

        void MovePhoto(int delta)
        {
            if (entries.Count == 0) return;
            int next = NextVisibleIndex(currentIndex, delta);
            if (next >= 0) ShowPhoto(next);
            else if (delta < 0) SetStatus("已经是第一张");
        }

        int LastVisibleIndex()
        {
            for (int i = entries.Count - 1; i >= 0; i--)
                if (!entries[i].Deleted) return i;
            return -1;
        }

        // Exit only when everything is done AND current photo is the last
        // visible one. While reviewing earlier photos, 下一张 navigates.
        bool IsExitMode()
        {
            return AllDone() && currentIndex >= 0 && currentIndex == LastVisibleIndex();
        }

        int FirstUnsavedIndex()
        {
            for (int i = 0; i < entries.Count; i++)
                if (!entries[i].Deleted && !entries[i].Saved) return i;
            return -1;
        }

        void UpdateNextButton()
        {
            if (nextButton == null) return;
            if (IsExitMode())
            {
                nextButton.Text = "退 出";
                nextButton.BackColor = Red;
                nextButton.Font = NavFontBold;
            }
            else
            {
                nextButton.Text = "下一张";
                nextButton.BackColor = Color.FromArgb(52, 52, 62);
                nextButton.Font = NavFont;
            }
        }

        void OnNextClicked()
        {
            if (IsExitMode()) { Close(); return; }
            int next = NextVisibleIndex(currentIndex, 1);
            if (next >= 0) { ShowPhoto(next); return; }
            int unsaved = FirstUnsavedIndex();
            if (unsaved >= 0) { ShowPhoto(unsaved); SetStatus("前面还有未标注照片，已跳转：" + Path.GetFileName(entries[unsaved].Path)); }
            else if (VisibleCount() > 0) SetStatus("已经是最后一张");
        }

        void SetScore(int dim, int value, bool fromClick)
        {
            if (loadFailed)
            {
                PlaySound(1);
                SetStatus("图片打开失败，不能评分。请重试打开或跳过这张");
                return;
            }
            bool changed = scoreValues[dim] != value;
            scoreValues[dim] = value;
            if (fromClick || changed) PlayScoreTone(value);
            RefreshButtons(dim);
            dimLabels[dim].ForeColor = Color.FromArgb(120, 200, 255);
        }

        void RefreshButtons(int dim)
        {
            int v = scoreValues[dim];
            for (int n = 1; n <= 5; n++)
            {
                Button b = scoreButtons[dim][n - 1];
                if (n == v)
                {
                    b.BackColor = Color.FromArgb(230, 90, 20);
                    b.ForeColor = Color.White;
                    b.FlatAppearance.BorderColor = Color.White;
                    b.FlatAppearance.BorderSize = 3;
                    b.Font = ScoreFontBig;
                }
                else
                {
                    b.BackColor = Color.FromArgb(52, 52, 62);
                    b.ForeColor = Color.White;
                    b.FlatAppearance.BorderColor = Color.FromArgb(90, 90, 105);
                    b.FlatAppearance.BorderSize = 1;
                    b.Font = ScoreFont;
                    b.AccessibleRole = AccessibleRole.PushButton;
                }
            }
        }

        void SaveCurrent()
        {
            if (currentIndex < 0) { MessageBox.Show("先导入照片"); return; }
            if (loadFailed) { PlaySound(1); MessageBox.Show("图片打开失败，不能保存。请点「重新打开图片」重试，或跳过这张。"); return; }
            if (userName == "") { MessageBox.Show("先登录用户"); Login(false); if (userName == "") return; }
            // Every dimension must be scored; name the missing ones and highlight them.
            List<string> missing = new List<string>();
            for (int d = 0; d < 5; d++)
            {
                if (scoreValues[d] < 1 || scoreValues[d] > 5)
                {
                    missing.Add(Dims[d]);
                    dimLabels[d].ForeColor = Color.FromArgb(255, 90, 90);
                }
            }
            if (missing.Count > 0)
            {
                PlaySound(1);
                string msg = "「" + string.Join("、", missing.ToArray()) + "」还没打分，打完才能保存";
                SetStatus(msg);
                MessageBox.Show(msg);
                return;
            }
            int[] scores = (int[])scoreValues.Clone();
            PhotoEntry entry = entries[currentIndex];
            string src = entry.Path;
            string dir = Path.GetDirectoryName(src);
            string baseName = Path.GetFileNameWithoutExtension(src);
            baseName = Regex.Replace(baseName, @"_?清澈\d_?发绿\d_?发[黑黄]\d_?颗粒\d_?综合\d.*$", "");
            string newName = baseName
                + "清澈" + scores[0] + "发绿" + scores[1] + "发黄" + scores[2]
                + "颗粒" + scores[3] + "综合" + scores[4] + userName
                + Path.GetExtension(src);
            // Already inside the 已标注 folder (re-scoring): rename in place, no duplicate.
            string outDir = Path.GetFileName(dir) == "已标注" ? dir : Path.Combine(dir, "已标注");
            string dest = Path.Combine(outDir, newName);

            if (!string.Equals(src, dest, StringComparison.OrdinalIgnoreCase) && File.Exists(dest))
            {
                PlaySound(1);
                MessageBox.Show("已标注文件夹里已有同名文件：\n" + newName + "\n分数已保留，未保存。");
                return;
            }
            try
            {
                Directory.CreateDirectory(outDir);
            }
            catch (Exception ex)
            {
                PlaySound(2);
                MessageBox.Show("创建「已标注」文件夹失败，分数已保留：\n" + ex.Message);
                return;
            }
            // Legacy label: archive old filename + old scores FIRST. If archiving
            // fails, keep original name and current draft; never claim success.
            if (entry.LegacyBlack)
            {
                int[] oldPartial = ParseLegacyPartial(Path.GetFileNameWithoutExtension(src));
                string oldScores = oldPartial == null ? ("历史发黑:" + entry.LegacyBlackValue)
                    : "清澈" + oldPartial[0] + "发绿" + oldPartial[1] + "发黑" + entry.LegacyBlackValue
                      + "颗粒" + oldPartial[3] + "综合" + oldPartial[4];
                try
                {
                    string archivePath = Path.Combine(outDir, "历史标签记录.txt");
                    bool alreadyArchived = false;
                    if (File.Exists(archivePath))
                    {
                        foreach (string line in File.ReadAllLines(archivePath))
                            if (line.Contains("原文件:" + Path.GetFileName(src))
                                && line.Contains("新文件:" + newName))
                            { alreadyArchived = true; break; }
                    }
                    if (!alreadyArchived)
                    using (FileStream fs = new FileStream(archivePath,
                        FileMode.Append, FileAccess.Write, FileShare.Read))
                    using (StreamWriter w = new StreamWriter(fs))
                    {
                        w.Write(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\t原文件:" + Path.GetFileName(src)
                            + "\t旧分数:" + oldScores + "\t新文件:" + newName + "\t用户:" + userName + "\r\n");
                        w.Flush(); fs.Flush(true);
                    }
                }
                catch (Exception ex)
                {
                    PlaySound(2);
                    MessageBox.Show("历史标签留档失败，未改名、未保存，分数草稿已保留：\n" + ex.Message);
                    SetStatus("留档失败，未保存：" + Path.GetFileName(src));
                    return;
                }
            }
            if (!string.Equals(src, dest, StringComparison.OrdinalIgnoreCase))
            {
                canvas.Unload();
                try { File.Move(src, dest); }
                catch (Exception ex)
                {
                    // Reload the same photo but KEEP the scores already entered.
                    PlaySound(2);
                    MessageBox.Show("保存失败，分数已保留：\n" + ex.Message);
                    string err;
                    loadFailed = !canvas.TryLoadImage(src, out err); loadError = loadFailed ? err : "";
                    return;
                }
                entry.Path = dest;
            }
            bool wasSaved = entry.Saved;
            entry.LegacyBlack = false; // already archived before rename above
            entry.NeedsCheck = false;
            entry.Saved = true;
            UpdateProgress();
            SetStatus((wasSaved ? "已改分保存：" : "已保存：") + newName);
            if (AllDone())
            {
                string err;
                loadFailed = !canvas.TryLoadImage(entry.Path, out err);
                UpdateNextButton();
                SetStatus(IsExitMode() ? "全部标注完成！点「退出」关闭软件，或点「上一张」回看改分" : "全部标注完成！可回看改分，翻到最后一张时「下一张」变「退出」");
            }
            else
            {
                int next = -1;
                for (int i = currentIndex + 1; i < entries.Count; i++)
                    if (!entries[i].Deleted && !entries[i].Saved) { next = i; break; }
                if (next < 0) next = FirstUnsavedIndex();
                if (next >= 0) ShowPhoto(next);
            }
        }

        // Legacy quarantine (<=2.3) under AppData. Kept readable forever:
        // old records are honored, old photos are never auto-migrated/cleaned.
        string LegacyQuarantineDir()
        {
            string d = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData), "BlueFlyingFishSimple", "quarantine");
            Directory.CreateDirectory(d);
            return d;
        }

        // New quarantine lives on the same disk as the photo (root-level
        // hidden folder), so deleted photos do not pile up on C:.
        // Throws when unavailable; caller must cancel the delete.
        string QuarantineDirFor(string photoPath)
        {
            string root = Path.GetPathRoot(Path.GetFullPath(photoPath));
            if (string.IsNullOrEmpty(root))
                throw new IOException("无法确定照片所在磁盘：" + photoPath);
            string d = Path.Combine(root, ".BlueFlyingFishQuarantine");
            Directory.CreateDirectory(d);
            try
            {
                FileAttributes at = File.GetAttributes(d);
                if ((at & FileAttributes.Hidden) == 0)
                    File.SetAttributes(d, at | FileAttributes.Hidden);
            }
            catch { }
            // Prove writability before journaling/moving anything.
            string probe = Path.Combine(d, ".probe." + Guid.NewGuid().ToString("N"));
            using (FileStream fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { fs.Flush(true); }
            File.Delete(probe);
            return d;
        }

        string RecoveryPath()
        {
            return Path.Combine(LegacyQuarantineDir(), "recovery.tsv");
        }

        void LoadRecoveryRecords()
        {
            recoveryRecords.Clear();
            try
            {
                string p = RecoveryPath();
                if (!File.Exists(p)) return;
                foreach (string line in File.ReadAllLines(p))
                {
                    string[] f = line.Split('\t');
                    if (f.Length < 2) continue;
                    string trash = Path.IsPathRooted(f[0]) ? f[0] : Path.Combine(LegacyQuarantineDir(), f[0]); // new: full path; old: filename in AppData
                    string state = f.Length >= 3 ? f[2] : "done";
                    bool trashExists = File.Exists(trash);
                    bool origExists = File.Exists(f[1]);
                    if (state == "pending" && !trashExists && origExists)
                        continue; // journaled but move never happened: photo safe, drop record
                    if (!trashExists && origExists)
                        continue; // already restored, stale record
                    if (!trashExists && !origExists)
                        continue; // nothing recoverable left
                    // pending + trash exists: half-finished delete, keep record;
                    // undo stops on same-name instead of overwriting.
                    bool duplicate = false;
                    foreach (DeletedRecord existing in recoveryRecords)
                        if (string.Equals(existing.TrashPath, trash, StringComparison.OrdinalIgnoreCase))
                        { duplicate = true; break; }
                    if (duplicate) continue;
                    DeletedRecord rec = new DeletedRecord();
                    rec.TrashPath = trash; rec.OriginalPath = f[1]; rec.Index = -1;
                    rec.State = trashExists && !origExists ? "done" : state;
                    recoveryRecords.Add(rec);
                }
            }
            catch { }
        }

        // Throws on failure: callers must not move the photo if journaling fails.
        void SaveRecoveryRecords()
        {
            List<string> lines = new List<string>();
            foreach (DeletedRecord r in recoveryRecords)
                lines.Add(r.TrashPath + "\t" + r.OriginalPath + "\t" + (r.State ?? "done")); // full quarantine path
            string dest = RecoveryPath();
            if (File.Exists(dest)
                && (File.GetAttributes(dest) & FileAttributes.ReadOnly) != 0)
                throw new IOException("recovery.tsv is read-only");
            string tmp = dest + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (FileStream fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (StreamWriter w = new StreamWriter(fs))
                {
                    foreach (string line in lines) w.Write(line + "\r\n");
                    w.Flush(); fs.Flush(true);
                }
                if (File.Exists(dest)) File.Replace(tmp, dest, null);
                else File.Move(tmp, dest);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        void DeleteCurrent()
        {
            if (currentIndex < 0) return;
            PhotoEntry entry = entries[currentIndex];
            string src = entry.Path;
            if (MessageBox.Show("删除这张图片？（可撤销删除恢复）\n" + Path.GetFileName(src),
                "删除图片", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            canvas.Unload();
            string trashDir;
            try { trashDir = QuarantineDirFor(src); }
            catch (Exception ex)
            {
                PlaySound(2);
                MessageBox.Show("照片所在磁盘的删除隔离目录不可用，已取消删除，照片未动：\n" + ex.Message);
                string err0; loadFailed = !canvas.TryLoadImage(src, out err0); loadError = loadFailed ? err0 : "";
                return;
            }
            string trashPath = Path.Combine(trashDir,
                Guid.NewGuid().ToString("N") + "_" + Path.GetFileName(src));
            DeletedRecord rec = new DeletedRecord();
            rec.Entry = entry; rec.OriginalPath = src; rec.TrashPath = trashPath;
            rec.Index = currentIndex; rec.State = "pending";
            // Journal FIRST: if the record cannot be saved reliably, do not move.
            recoveryRecords.Add(rec);
            try { SaveRecoveryRecords(); }
            catch (Exception ex)
            {
                recoveryRecords.Remove(rec);
                PlaySound(2);
                MessageBox.Show("恢复记录保存失败，照片未删除：\n" + ex.Message);
                string err; loadFailed = !canvas.TryLoadImage(src, out err); loadError = loadFailed ? err : "";
                return;
            }
            try { File.Move(src, trashPath); }
            catch (Exception ex)
            {
                recoveryRecords.Remove(rec);
                try { SaveRecoveryRecords(); } catch { }
                PlaySound(2);
                MessageBox.Show("删除失败：" + ex.Message);
                string err; loadFailed = !canvas.TryLoadImage(src, out err); loadError = loadFailed ? err : "";
                return;
            }
            rec.State = "done";
            try { SaveRecoveryRecords(); }
            catch { /* pending record + moved photo is recognized on restart */ }
            deletedStack.Push(rec);
            entry.Deleted = true;
            PlaySound(1);
            UpdateProgress();
            int next = NextVisibleIndex(currentIndex, 1);
            if (next < 0) next = NextVisibleIndex(currentIndex, -1);
            if (next >= 0) ShowPhoto(next);
            else { currentIndex = -1; canvas.Unload(); UpdateNextButton(); }
            SetStatus("已删除：" + Path.GetFileName(src) + "（编辑→撤销删除可恢复）");
        }

        void UndoDelete()
        {
            DeletedRecord rec = null;
            if (deletedStack.Count > 0) rec = deletedStack.Peek();
            else if (recoveryRecords.Count > 0) rec = recoveryRecords[recoveryRecords.Count - 1];
            if (rec == null) { MessageBox.Show("没有可撤销的删除"); return; }
            if (!File.Exists(rec.TrashPath))
            {
                PlaySound(2);
                MessageBox.Show("隔离目录里找不到这张照片，无法恢复：\n" + rec.TrashPath);
                return;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(rec.OriginalPath));
                if (File.Exists(rec.OriginalPath))
                {
                    PlaySound(1);
                    MessageBox.Show("原位置已有同名文件，无法恢复：\n" + rec.OriginalPath);
                    return;
                }
                File.Move(rec.TrashPath, rec.OriginalPath);
            }
            catch (Exception ex)
            {
                PlaySound(2);
                MessageBox.Show("撤销删除失败：" + ex.Message);
                return;
            }
            if (deletedStack.Count > 0 && deletedStack.Peek() == rec) deletedStack.Pop();
            recoveryRecords.Remove(rec);
            try { SaveRecoveryRecords(); }
            catch { /* stale record is dropped on next restart */ }
            UpdateProgress();
            if (rec.Entry != null)
            {
                rec.Entry.Deleted = false;
                rec.Entry.Path = rec.OriginalPath;
                UpdateProgress();
                ShowPhoto(rec.Index);
            }
            SetStatus("已恢复：" + Path.GetFileName(rec.OriginalPath));
        }

        void UpdateProgress()
        {
            int total = VisibleCount();
            int done = SavedVisibleCount();
            int pct = total == 0 ? 0 : (int)Math.Round(100.0 * done / total);
            progressLabel.Text = "已标注 " + done + " / " + total + "   " + pct + "%  ";
            progressFill.Width = progressTrack.Width * pct / 100;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (progressTrack != null) UpdateProgress();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (canvas != null) canvas.Unload();
            if (scorePlayers != null) foreach (SoundPlayer pl in scorePlayers) if (pl != null) pl.Dispose();
            if (warnPlayer != null) warnPlayer.Dispose();
            if (errorPlayer != null) errorPlayer.Dispose();
            foreach (MemoryStream ms in toneStreams) ms.Dispose();
            if (ownIcon != null) ownIcon.Dispose();
            base.OnFormClosed(e);
        }
    }

    public class ImageCanvas : Panel
    {
        Image image;
        string errorText;
        public void ShowError(string text) { errorText = text; Invalidate(); }
        float scale = 1f;
        PointF offset = new PointF(0, 0);
        bool dragging = false;
        Point dragStart;
        PointF offsetStart;

        public ImageCanvas()
        {
            BackColor = Color.FromArgb(24, 24, 29);
            DoubleBuffered = true;
        }

        // Returns false instead of crashing on a bad/locked file.
        // The decoded image is cloned into an independent Bitmap so no stream
        // or file handle stays alive (GDI+ requires the source stream to live
        // as long as an Image.FromStream image is used).
        public bool TryLoadImage(string path, out string error)
        {
            error = null;
            Unload();
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (MemoryStream ms = new MemoryStream())
                {
                    fs.CopyTo(ms);
                    ms.Position = 0;
                    using (Image tmp = Image.FromStream(ms))
                    {
                        image = new Bitmap(tmp);
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                image = null;
                Invalidate();
                return false;
            }
            Fit();
            return true;
        }

        public void Unload()
        {
            if (image != null) { image.Dispose(); image = null; }
            Invalidate();
        }

        public void Fit()
        {
            if (image == null) { Invalidate(); return; }
            if (Width <= 0 || Height <= 0) { Invalidate(); return; }
            scale = Math.Min((float)Width / image.Width, (float)Height / image.Height);
            offset = new PointF((Width - image.Width * scale) / 2f, (Height - image.Height * scale) / 2f);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (image == null)
            {
                if (errorText != null)
                {
                    using (Font ef = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold))
                    {
                        SizeF esz = e.Graphics.MeasureString(errorText, ef);
                        e.Graphics.DrawString(errorText, ef, Brushes.IndianRed,
                            Math.Max(10, (Width - esz.Width) / 2), Math.Max(10, (Height - esz.Height) / 2));
                    }
                    return;
                }
                string t = "导入照片后在这里显示";
                SizeF sz = e.Graphics.MeasureString(t, Font);
                e.Graphics.DrawString(t, Font, Brushes.Gray, (Width - sz.Width) / 2, (Height - sz.Height) / 2);
                return;
            }
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(image, offset.X, offset.Y, image.Width * scale, image.Height * scale);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (image == null) return;
            float old = scale;
            scale *= e.Delta > 0 ? 1.15f : 1f / 1.15f;
            if (scale < 0.02f) scale = 0.02f;
            if (scale > 20f) scale = 20f;
            offset.X = e.X - (e.X - offset.X) * scale / old;
            offset.Y = e.Y - (e.Y - offset.Y) * scale / old;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            dragging = true; dragStart = e.Location; offsetStart = offset;
            Focus();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;
            offset = new PointF(offsetStart.X + e.X - dragStart.X, offsetStart.Y + e.Y - dragStart.Y);
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            dragging = false;
        }

        protected override void OnDoubleClick(EventArgs e)
        {
            base.OnDoubleClick(e);
            Fit();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Invalidate();
        }
    }

    public class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColors()) { }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = Color.White;
            base.OnRenderItemText(e);
        }
    }

    public class DarkColors : ProfessionalColorTable
    {
        public override Color MenuItemSelected { get { return Color.FromArgb(30, 120, 220); } }
        public override Color MenuItemBorder { get { return Color.FromArgb(30, 120, 220); } }
        public override Color ToolStripDropDownBackground { get { return Color.FromArgb(38, 38, 46); } }
        public override Color ImageMarginGradientBegin { get { return Color.FromArgb(38, 38, 46); } }
        public override Color ImageMarginGradientMiddle { get { return Color.FromArgb(38, 38, 46); } }
        public override Color ImageMarginGradientEnd { get { return Color.FromArgb(38, 38, 46); } }
        public override Color MenuBorder { get { return Color.FromArgb(70, 70, 82); } }
    }
}
