// =====================================================================
//  NetMonitor — petit moniteur réseau flottant pour Windows
//  Débit en temps réel, graphique, ping, consommation (session / jour / mois),
//  IP, vitesse du lien, Wi-Fi, test de débit.
//
//  Compilation : double-clic sur Compiler.bat (utilise le compilateur C#
//  du .NET Framework 4, déjà présent dans Windows 10/11). Code en C# 5.
// =====================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("NetMonitor")]
[assembly: System.Reflection.AssemblyProduct("NetMonitor")]
[assembly: System.Reflection.AssemblyDescription("Moniteur réseau flottant")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

namespace NetMonitor
{
    // -----------------------------------------------------------------
    //  Point d'entrée
    // -----------------------------------------------------------------
    static class Program
    {
        const string MutexName = "NetMonitor_SingleInstance_5d1c";
        const string ShowEventName = "NetMonitor_ShowWindow_5d1c";

        [STAThread]
        static void Main(string[] args)
        {
            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    // Déjà lancé : on demande à l'instance existante de se réafficher.
                    try { using (var ev = EventWaitHandle.OpenExisting(ShowEventName)) ev.Set(); }
                    catch { }
                    return;
                }

                try { Native.SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.Write(e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write(e.ExceptionObject as Exception);

                bool startedByWindows = args.Any(a => a.Equals("--demarrage", StringComparison.OrdinalIgnoreCase));
                var form = new MonitorForm(startedByWindows);

                var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                var listener = new Thread(delegate ()
                {
                    while (true)
                    {
                        showEvent.WaitOne();
                        try { form.BeginInvoke(new Action(form.ShowFromOutside)); } catch { }
                    }
                });
                listener.IsBackground = true;
                listener.Start();

                Application.Run(form);
                GC.KeepAlive(mutex);
            }
        }
    }

    // -----------------------------------------------------------------
    //  Fenêtre principale
    // -----------------------------------------------------------------
    sealed class MonitorForm : Form
    {
        const int HIST = 60;                       // secondes affichées dans le graphique
        const int YHead = 8, YSpeed = 29, YGraph = 60, HGraph = 44, YTot = 112, RowH = 17;
        const int YInfo = YTot + 3 * RowH + 3, YTest = YInfo + 16, WFull = 260, HCompact = 28;

        static readonly Color CBg = Color.FromArgb(22, 24, 30);
        static readonly Color CPanel = Color.FromArgb(33, 36, 45);
        static readonly Color CBorder = Color.FromArgb(58, 62, 74);
        static readonly Color CText = Color.FromArgb(232, 234, 240);
        static readonly Color CDim = Color.FromArgb(142, 148, 164);
        static readonly Color CDown = Color.FromArgb(56, 189, 248);
        static readonly Color CUp = Color.FromArgb(251, 146, 60);
        static readonly Color COk = Color.FromArgb(74, 222, 128);
        static readonly Color CWarn = Color.FromArgb(250, 204, 21);
        static readonly Color CBad = Color.FromArgb(248, 113, 113);
        const TextFormatFlags TF = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

        readonly Settings cfg;
        readonly UsageStore usage = new UsageStore();
        readonly NetSampler net = new NetSampler();
        readonly PingWorker ping = new PingWorker();
        readonly WifiWorker wifi = new WifiWorker();
        readonly SpeedTest speed = new SpeedTest();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        ToolStripMenuItem miTop, miCompact, miBits, miBytes, miOpacity, miIface, miTest, miAutoStart, miHide;
        Form historyForm;

        readonly float[] hRx = new float[HIST], hTx = new float[HIST];
        readonly float scale;
        readonly Font fSmall, fTiny, fBig, fCompact;
        readonly Icon appIcon;
        int compactCol, compactPing;

        double rxRate, txRate;
        long sessRx, sessTx;
        int tick;
        bool startHidden, quitting, hotkeyOk, saveSoon;
        bool dragging, dragMoved;
        Point dragCursor, dragOrigin;
        int pingLast = -1, pingLoss, pingFails, pingCount;
        string ssid;
        int signal = -1;

        public MonitorForm(bool startedByWindows)
        {
            cfg = Settings.Load();
            usage.Load();
            net.Selection = cfg.Iface;

            using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = Math.Max(1f, g.DpiX / 96f);
            fSmall = new Font("Segoe UI", 9f);
            fTiny = new Font("Segoe UI", 8f);
            fBig = new Font("Segoe UI Semibold", 12.5f);
            fCompact = new Font("Segoe UI Semibold", 9.5f);
            compactCol = Math.Max(TextRenderer.MeasureText("↓ 88,8 Mb/s", fCompact, Size.Empty, TF).Width,
                                  TextRenderer.MeasureText("↓ 88,8 Mo/s", fCompact, Size.Empty, TF).Width);
            compactPing = TextRenderer.MeasureText("888 ms", fSmall, Size.Empty, TF).Width;

            Text = "NetMonitor";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            MaximizeBox = false;
            MinimizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = CBg;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            TopMost = cfg.TopMost;
            Opacity = Clamp(cfg.Opacity, 30, 100) / 100.0;

            appIcon = LoadAppIcon();
            Icon = appIcon;
            ClientSize = ComputeSize();
            Location = InitialLocation();

            BuildMenu();
            ContextMenuStrip = menu;
            tray.Icon = appIcon;
            tray.Text = "NetMonitor";
            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) SetHidden(Visible); };
            tray.Visible = true;

            // Si le démarrage auto est actif, on remet le chemin à jour (au cas où l'exe a été déplacé).
            if (AutoStart.IsOn()) AutoStart.Set(true);

            // Lancé manuellement : on s'affiche toujours. Lancé par Windows : on respecte le dernier état.
            startHidden = startedByWindows && cfg.Hidden;
            if (!startHidden) cfg.Hidden = false;

            SystemEvents.SessionEnding += OnSessionEnding;
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;

            timer.Interval = 1000;
            timer.Tick += OnTick;
            timer.Start();
            OnTick(null, EventArgs.Empty);
        }

        // ---------- cycle de vie de la fenêtre ----------

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80;            // WS_EX_TOOLWINDOW : pas dans Alt+Tab
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void SetVisibleCore(bool value)
        {
            if (startHidden)
            {
                startHidden = false;
                value = false;
                if (!IsHandleCreated) CreateHandle();
            }
            base.SetVisibleCore(value);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { hotkeyOk = Native.RegisterHotKey(Handle, 1, 0x0001 | 0x0002 | 0x4000, (uint)Keys.N); }  // Ctrl+Alt+N
            catch { hotkeyOk = false; }
            Native.RoundCorners(Handle);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            try { Native.UnregisterHotKey(Handle, 1); } catch { }
            base.OnHandleDestroyed(e);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ApplyTopMost();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 1)   // WM_HOTKEY
            {
                SetHidden(Visible);
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;            // Alt+F4 : on cache au lieu de quitter
                SetHidden(true);
                return;
            }
            timer.Stop();
            usage.Save();
            cfg.X = Left;
            cfg.Y = Top;
            cfg.Save();
            SystemEvents.SessionEnding -= OnSessionEnding;
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosing(e);
        }

        void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            usage.Save();
            cfg.Save();
        }

        void OnDisplayChanged(object sender, EventArgs e)
        {
            try { if (IsHandleCreated) BeginInvoke(new Action(() => PlaceWindow(ClientSize))); } catch { }
        }

        public void ShowFromOutside()
        {
            SetHidden(false);
        }

        // ---------- mesure toutes les secondes ----------

        void OnTick(object sender, EventArgs e)
        {
            try
            {
                double rx, tx;
                long drx, dtx;
                net.Sample(out rx, out tx, out drx, out dtx);
                rxRate = rx;
                txRate = tx;
                sessRx += drx;
                sessTx += dtx;
                usage.Add(drx, dtx);
                Push(hRx, (float)rx);
                Push(hTx, (float)tx);

                if (tick % 2 == 0) ping.Kick(cfg.PingHost);
                if (tick % 10 == 0) { if (net.IsWifi) wifi.Kick(); else wifi.Clear(); }
                ping.Read(out pingLast, out pingLoss, out pingFails, out pingCount);
                wifi.Read(out ssid, out signal);
                if (!net.IsWifi) { ssid = null; signal = -1; }

                if (tick % 60 == 59) usage.Save();
                if (saveSoon) { cfg.Save(); saveSoon = false; }

                UpdateTrayText();
                UpdateSize();
                if (Visible) Invalidate();
                tick++;
            }
            catch (Exception ex) { Log.Write(ex); }
        }

        void UpdateTrayText()
        {
            string t = "NetMonitor\n↓ " + Fmt.Speed(rxRate, cfg.Bits) + "   ↑ " + Fmt.Speed(txRate, cfg.Bits);
            if (pingLast >= 0) t += "\nPing " + pingLast + " ms";
            if (t.Length > 63) t = t.Substring(0, 63);
            tray.Text = t;
        }

        // ---------- dessin ----------

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int W = ClientSize.Width, H = ClientSize.Height;
            if (cfg.Compact) PaintCompact(g, W, H); else PaintFull(g, W, H);
            g.SmoothingMode = SmoothingMode.None;
            using (var p = new Pen(CBorder)) g.DrawRectangle(p, 0, 0, W - 1, H - 1);
        }

        void PaintFull(Graphics g, int W, int H)
        {
            int x0 = S(10), x1 = W - S(10);

            // En-tête : état + nom de la connexion + ping
            int y = S(YHead);
            int lineH = TextRenderer.MeasureText(g, "Ag", fSmall, Size.Empty, TF).Height;
            DrawDot(g, x0, y + lineH / 2, StatusColor());
            string pt = PingText();
            int pw = Measure(g, pt, fSmall);
            TextRenderer.DrawText(g, pt, fSmall, new Point(x1 - pw, y), pingLast < 0 ? CDim : CText, TF);
            int hx = x0 + S(14);
            TextRenderer.DrawText(g, HeaderText(), fSmall, new Rectangle(hx, y, Math.Max(10, x1 - pw - S(8) - hx), lineH),
                                  CText, TF | TextFormatFlags.EndEllipsis);

            // Débits
            y = S(YSpeed);
            TextRenderer.DrawText(g, "↓ " + Fmt.Speed(rxRate, cfg.Bits), fBig, new Point(x0 - S(1), y), CDown, TF);
            TextRenderer.DrawText(g, "↑ " + Fmt.Speed(txRate, cfg.Bits), fBig, new Point(W / 2 + S(6), y), CUp, TF);

            // Graphique des 60 dernières secondes
            PaintGraph(g, new Rectangle(x0, S(YGraph), x1 - x0, S(HGraph)));

            // Consommation
            y = S(YTot);
            DrawTotalRow(g, "Session", sessRx, sessTx, y);
            long[] d = usage.Day(DateTime.Now);
            DrawTotalRow(g, "Aujourd'hui", d[0], d[1], y + S(RowH));
            long[] m = usage.Month(DateTime.Now);
            DrawTotalRow(g, "Ce mois", m[0], m[1], y + S(RowH) * 2);

            // Infos de connexion
            TextRenderer.DrawText(g, InfoText(), fTiny, new Rectangle(x0, S(YInfo), x1 - x0, S(15)), CDim,
                                  TF | TextFormatFlags.EndEllipsis);

            // Test de débit
            if (ShowTestRow())
            {
                Color c = speed.Running ? CWarn : (speed.Status != null ? CBad : CText);
                TextRenderer.DrawText(g, TestText(), fTiny, new Rectangle(x0, S(YTest), x1 - x0, S(15)), c,
                                      TF | TextFormatFlags.EndEllipsis);
            }
        }

        void PaintCompact(Graphics g, int W, int H)
        {
            int th = TextRenderer.MeasureText(g, "Ag", fCompact, Size.Empty, TF).Height;
            int y = (H - th) / 2;
            int x = S(9);
            DrawDot(g, x, H / 2, StatusColor());
            x += S(14);
            TextRenderer.DrawText(g, "↓ " + Fmt.Speed(rxRate, cfg.Bits), fCompact, new Point(x, y), CDown, TF);
            x += compactCol + S(10);
            TextRenderer.DrawText(g, "↑ " + Fmt.Speed(txRate, cfg.Bits), fCompact, new Point(x, y), CUp, TF);
            string pt = PingText();
            int pw = Measure(g, pt, fSmall);
            int sh = TextRenderer.MeasureText(g, "Ag", fSmall, Size.Empty, TF).Height;
            TextRenderer.DrawText(g, pt, fSmall, new Point(W - S(9) - pw, (H - sh) / 2), CDim, TF);
        }

        void PaintGraph(Graphics g, Rectangle r)
        {
            float max = 10 * 1024f;   // échelle minimale : 10 Ko/s
            for (int i = 0; i < HIST; i++) { if (hRx[i] > max) max = hRx[i]; if (hTx[i] > max) max = hTx[i]; }
            float top = max * 1.15f;
            using (GraphicsPath path = RoundRect(r, S(6)))
            {
                using (var b = new SolidBrush(CPanel)) g.FillPath(b, path);
                g.SetClip(path);
                float stepX = (r.Width - 1) / (float)(HIST - 1);
                float bottom = r.Bottom - 1, hh = r.Height - S(4);
                var pr = new PointF[HIST];
                var pt = new PointF[HIST];
                for (int i = 0; i < HIST; i++)
                {
                    float x = r.Left + i * stepX;
                    pr[i] = new PointF(x, bottom - hRx[i] / top * hh);
                    pt[i] = new PointF(x, bottom - hTx[i] / top * hh);
                }
                var area = new PointF[HIST + 2];
                Array.Copy(pr, area, HIST);
                area[HIST] = new PointF(r.Right - 1, bottom + 2);
                area[HIST + 1] = new PointF(r.Left, bottom + 2);
                using (var b = new SolidBrush(Color.FromArgb(60, CDown))) g.FillPolygon(b, area);
                using (var p = new Pen(CDown, 1.6f * scale)) g.DrawLines(p, pr);
                using (var p = new Pen(CUp, 1.4f * scale)) g.DrawLines(p, pt);
                g.ResetClip();
            }
            string lbl = "max " + Fmt.Speed(max, cfg.Bits);
            Size ls = TextRenderer.MeasureText(g, lbl, fTiny, Size.Empty, TF);
            var lr = new Rectangle(r.Right - ls.Width - S(9), r.Top + S(2), ls.Width + S(6), ls.Height + S(2));
            using (var b = new SolidBrush(Color.FromArgb(215, CPanel))) g.FillRectangle(b, lr);
            TextRenderer.DrawText(g, lbl, fTiny, new Point(lr.Left + S(3), lr.Top + S(1)), CDim, TF);
        }

        void DrawTotalRow(Graphics g, string label, long rx, long tx, int y)
        {
            int x0 = S(10), c1 = S(98), c2 = S(180);
            int aw = Measure(g, "↓", fSmall) + S(3);
            TextRenderer.DrawText(g, label, fSmall, new Point(x0, y), CDim, TF);
            TextRenderer.DrawText(g, "↓", fSmall, new Point(c1, y), CDown, TF);
            TextRenderer.DrawText(g, Fmt.Size(rx), fSmall, new Point(c1 + aw, y), CText, TF);
            TextRenderer.DrawText(g, "↑", fSmall, new Point(c2, y), CUp, TF);
            TextRenderer.DrawText(g, Fmt.Size(tx), fSmall, new Point(c2 + aw, y), CText, TF);
        }

        void DrawDot(Graphics g, int x, int yCenter, Color c)
        {
            int d = S(8);
            using (var b = new SolidBrush(c)) g.FillEllipse(b, x, yCenter - d / 2, d, d);
        }

        Color StatusColor()
        {
            if (net.ActiveCount == 0) return CBad;
            if (pingCount == 0) return CDim;
            if (pingFails >= 3) return CBad;
            if (pingLast < 0 || pingLast > 250) return CUp;
            if (pingLast > 100 || pingLoss > 0) return CWarn;
            return COk;
        }

        string PingText()
        {
            if (pingCount == 0) return "…";
            if (pingLast < 0) return "— ms";
            return pingLast + " ms";
        }

        string HeaderText()
        {
            if (net.ActiveCount == 0) return "Aucune connexion";
            string t = net.Name ?? "Réseau";
            if (net.IsWifi && !string.IsNullOrEmpty(ssid)) t += " · " + ssid;
            if (net.ActiveCount > 1) t += "  +" + (net.ActiveCount - 1);
            return t;
        }

        string InfoText()
        {
            var parts = new List<string>();
            parts.Add(net.Ip ?? "pas d'IPv4");
            string link = Fmt.Link(net.LinkBps);
            if (link != null) parts.Add("Lien " + link);
            if (signal >= 0) parts.Add("Signal " + signal + " %");
            if (pingCount >= 5 && pingLoss > 0) parts.Add("Perte " + pingLoss + " %");
            return string.Join(" · ", parts.ToArray());
        }

        bool ShowTestRow()
        {
            if (speed.Running) return true;
            if (speed.Status != null) return (DateTime.Now - speed.StatusAt).TotalSeconds < 60;
            return speed.LastBps >= 0 && (DateTime.Now - speed.LastAt).TotalMinutes < 15;
        }

        string TestText()
        {
            if (speed.Running)
                return "Test de débit en cours…  " + (speed.LiveBps > 0 ? Fmt.Speed(speed.LiveBps, cfg.Bits) : "");
            if (speed.Status != null) return speed.Status;
            return "Débit testé : ↓ " + Fmt.Speed(speed.LastBps, cfg.Bits) + "  (à " + speed.LastAt.ToString("HH:mm") + ")";
        }

        // ---------- taille et position ----------

        Size ComputeSize()
        {
            if (cfg.Compact)
                return new Size(S(9) + S(14) + compactCol + S(10) + compactCol + S(12) + compactPing + S(9), S(HCompact));
            int h = (ShowTestRow() ? YTest : YInfo) + 16 + 6;
            return new Size(S(WFull), S(h));
        }

        void UpdateSize()
        {
            Size want = ComputeSize();
            if (ClientSize != want) PlaceWindow(want);
        }

        // Redimensionne en gardant le coin le plus proche du bord de l'écran, et reste dans l'écran.
        void PlaceWindow(Size want)
        {
            Rectangle wa = Screen.FromRectangle(Bounds).WorkingArea;
            Rectangle old = Bounds;
            bool keepRight = old.Left + old.Width / 2 > wa.Left + wa.Width / 2;
            bool keepBottom = old.Top + old.Height / 2 > wa.Top + wa.Height / 2;
            ClientSize = want;
            int x = keepRight ? old.Right - Width : old.Left;
            int y = keepBottom ? old.Bottom - Height : old.Top;
            x = Math.Max(wa.Left, Math.Min(x, wa.Right - Width));
            y = Math.Max(wa.Top, Math.Min(y, wa.Bottom - Height));
            Location = new Point(x, y);
            cfg.X = x;
            cfg.Y = y;
            Invalidate();
        }

        Point InitialLocation()
        {
            Size sz = Size;
            if (cfg.X != int.MinValue && cfg.Y != int.MinValue)
            {
                var probe = new Point(cfg.X + sz.Width / 2, cfg.Y + Math.Min(10, sz.Height / 2));
                foreach (Screen s in Screen.AllScreens)
                    if (s.WorkingArea.Contains(probe)) return new Point(cfg.X, cfg.Y);
            }
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            return new Point(wa.Right - sz.Width - S(16), wa.Bottom - sz.Height - S(16));
        }

        // ---------- souris : déplacer, double-clic, molette ----------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            dragging = true;
            dragMoved = false;
            dragCursor = Cursor.Position;
            dragOrigin = Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;
            Point c = Cursor.Position;
            int dx = c.X - dragCursor.X, dy = c.Y - dragCursor.Y;
            if (!dragMoved && Math.Abs(dx) < 3 && Math.Abs(dy) < 3) return;
            dragMoved = true;
            Location = Snap(new Point(dragOrigin.X + dx, dragOrigin.Y + dy));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging) return;
            dragging = false;
            Capture = false;
            if (dragMoved) { cfg.X = Left; cfg.Y = Top; saveSoon = true; }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button == MouseButtons.Left) ToggleCompact();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            cfg.Opacity = Clamp(cfg.Opacity + (e.Delta > 0 ? 5 : -5), 30, 100);
            Opacity = cfg.Opacity / 100.0;
            saveSoon = true;
        }

        // Aimante la fenêtre aux bords de l'écran.
        Point Snap(Point p)
        {
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int d = S(14);
            if (Math.Abs(p.X - wa.Left) < d) p.X = wa.Left;
            if (Math.Abs(p.Y - wa.Top) < d) p.Y = wa.Top;
            if (Math.Abs(p.X + Width - wa.Right) < d) p.X = wa.Right - Width;
            if (Math.Abs(p.Y + Height - wa.Bottom) < d) p.Y = wa.Bottom - Height;
            // reste entièrement visible sur l'écran où se trouve la souris
            p.X = Math.Max(wa.Left, Math.Min(p.X, wa.Right - Width));
            p.Y = Math.Max(wa.Top, Math.Min(p.Y, wa.Bottom - Height));
            return p;
        }

        // ---------- actions ----------

        void ToggleCompact()
        {
            cfg.Compact = !cfg.Compact;
            UpdateSize();
            cfg.Save();
        }

        void SetHidden(bool hide)
        {
            cfg.Hidden = hide;
            if (hide)
            {
                Hide();
                if (!cfg.HintShown)
                {
                    cfg.HintShown = true;
                    tray.ShowBalloonTip(5000, "NetMonitor tourne toujours",
                        "Clique sur l'icône ici" + (hotkeyOk ? " ou fais Ctrl+Alt+N" : "") + " pour réafficher la fenêtre.",
                        ToolTipIcon.Info);
                }
            }
            else
            {
                Show();
                ApplyTopMost();
                Invalidate();
            }
            cfg.Save();
        }

        void ApplyTopMost()
        {
            TopMost = cfg.TopMost;
            if (IsHandleCreated && Visible) Native.SetTop(Handle, cfg.TopMost);
        }

        void SelectIface(string id)
        {
            cfg.Iface = id;
            net.Selection = id;
            net.ForceRefresh();
            wifi.Clear();
            cfg.Save();
        }

        // ---------- menu (clic droit sur la fenêtre ou sur l'icône) ----------

        void BuildMenu()
        {
            miTop = new ToolStripMenuItem("Toujours au premier plan", null, (s, e) => { cfg.TopMost = !cfg.TopMost; ApplyTopMost(); cfg.Save(); });
            miCompact = new ToolStripMenuItem("Mode compact   (double-clic)", null, (s, e) => ToggleCompact());

            miBits = new ToolStripMenuItem("Bits  (Mb/s, comme ton forfait)", null, (s, e) => { cfg.Bits = true; cfg.Save(); Invalidate(); });
            miBytes = new ToolStripMenuItem("Octets  (Mo/s, comme les téléchargements)", null, (s, e) => { cfg.Bits = false; cfg.Save(); Invalidate(); });
            var miUnits = new ToolStripMenuItem("Unité de vitesse");
            miUnits.DropDownItems.AddRange(new ToolStripItem[] { miBits, miBytes });

            miOpacity = new ToolStripMenuItem("Opacité   (molette)");
            foreach (int v in new[] { 100, 90, 80, 70, 60, 50 })
            {
                int val = v;
                var it = new ToolStripMenuItem(val + " %", null, (s, e) => { cfg.Opacity = val; Opacity = val / 100.0; cfg.Save(); });
                it.Tag = val;
                miOpacity.DropDownItems.Add(it);
            }

            miIface = new ToolStripMenuItem("Interface réseau");
            miIface.DropDownItems.Add("…");
            miIface.DropDownOpening += (s, e) => FillIfaceMenu();

            miTest = new ToolStripMenuItem("Tester le débit", null, (s, e) => { speed.Start(); UpdateSize(); Invalidate(); });
            var miHist = new ToolStripMenuItem("Historique de consommation…", null, (s, e) => ShowHistory());
            var miReset = new ToolStripMenuItem("Remettre la session à zéro", null, (s, e) => { sessRx = 0; sessTx = 0; Invalidate(); });
            miAutoStart = new ToolStripMenuItem("Démarrer avec Windows", null, (s, e) => AutoStart.Set(!AutoStart.IsOn()));
            miHide = new ToolStripMenuItem("Masquer", null, (s, e) => SetHidden(Visible));
            var miQuit = new ToolStripMenuItem("Quitter", null, (s, e) => { quitting = true; Close(); });

            menu.Items.AddRange(new ToolStripItem[] {
                miTop, miCompact, miUnits, miOpacity, miIface,
                new ToolStripSeparator(),
                miTest, miHist, miReset,
                new ToolStripSeparator(),
                miAutoStart, miHide, miQuit });

            menu.Opening += (s, e) =>
            {
                miTop.Checked = cfg.TopMost;
                miCompact.Checked = cfg.Compact;
                miBits.Checked = cfg.Bits;
                miBytes.Checked = !cfg.Bits;
                foreach (ToolStripItem it in miOpacity.DropDownItems)
                {
                    var mi = it as ToolStripMenuItem;
                    if (mi != null && mi.Tag is int) mi.Checked = Math.Abs((int)mi.Tag - cfg.Opacity) < 5;
                }
                miTest.Enabled = !speed.Running;
                miAutoStart.Checked = AutoStart.IsOn();
                miHide.Text = (Visible ? "Masquer" : "Afficher") + (hotkeyOk ? "   (Ctrl+Alt+N)" : "");
            };
        }

        void FillIfaceMenu()
        {
            miIface.DropDownItems.Clear();
            var auto = new ToolStripMenuItem("Automatique (connexion Internet)", null, (s, e) => SelectIface("auto"));
            auto.Checked = cfg.Iface == "auto";
            miIface.DropDownItems.Add(auto);
            miIface.DropDownItems.Add(new ToolStripSeparator());
            var list = NetSampler.Candidates();
            if (list.Count == 0)
            {
                var none = new ToolStripMenuItem("Aucune interface active");
                none.Enabled = false;
                miIface.DropDownItems.Add(none);
            }
            foreach (NetworkInterface n in list)
            {
                string id = n.Id;
                string desc = n.Description ?? "";
                if (desc.Length > 42) desc = desc.Substring(0, 40) + "…";
                string label = (n.Name + "   —   " + desc).Replace("&", "&&");
                var it = new ToolStripMenuItem(label, null, (s, e) => SelectIface(id));
                it.Checked = cfg.Iface == id;
                miIface.DropDownItems.Add(it);
            }
        }

        void ShowHistory()
        {
            if (historyForm != null && !historyForm.IsDisposed) { historyForm.Activate(); return; }
            usage.Save();
            CultureInfo fr = Fmt.Fr;
            string row = "{0,-16}{1,11}{2,11}{3,11}";
            var sb = new StringBuilder();
            sb.AppendLine("Compté uniquement quand NetMonitor tourne.");
            sb.AppendLine();
            sb.AppendLine("PAR MOIS");
            sb.AppendLine(string.Format(row, "", "Reçu", "Envoyé", "Total"));
            var months = new SortedSet<string>(usage.All().Select(kv => kv.Key.Substring(0, 7)), StringComparer.Ordinal);
            foreach (string mk in months.Reverse().Take(12))
            {
                DateTime md = DateTime.ParseExact(mk + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
                long[] v = usage.Month(md);
                sb.AppendLine(string.Format(row, md.ToString("MMMM yyyy", fr), Fmt.Size(v[0]), Fmt.Size(v[1]), Fmt.Size(v[0] + v[1])));
            }
            if (months.Count == 0) sb.AppendLine("  (rien pour l'instant)");
            sb.AppendLine();
            sb.AppendLine("30 DERNIERS JOURS");
            sb.AppendLine(string.Format(row, "", "Reçu", "Envoyé", "Total"));
            for (int i = 0; i < 30; i++)
            {
                DateTime d = DateTime.Today.AddDays(-i);
                long[] v = usage.Day(d);
                if (v[0] + v[1] == 0) continue;
                sb.AppendLine(string.Format(row, d.ToString("ddd dd/MM", fr), Fmt.Size(v[0]), Fmt.Size(v[1]), Fmt.Size(v[0] + v[1])));
            }

            historyForm = new Form();
            historyForm.Text = "NetMonitor — Historique";
            historyForm.Icon = appIcon;
            historyForm.AutoScaleMode = AutoScaleMode.None;
            historyForm.StartPosition = FormStartPosition.CenterScreen;
            historyForm.ClientSize = new Size(S(480), S(540));
            historyForm.BackColor = CBg;
            historyForm.Padding = new Padding(S(12));
            historyForm.TopMost = cfg.TopMost;
            var tb = new TextBox();
            tb.Multiline = true;
            tb.ReadOnly = true;
            tb.WordWrap = false;
            tb.ScrollBars = ScrollBars.Vertical;
            tb.BorderStyle = BorderStyle.None;
            tb.Dock = DockStyle.Fill;
            tb.Font = new Font("Consolas", 10f);
            tb.BackColor = CBg;
            tb.ForeColor = CText;
            tb.Text = sb.ToString();
            historyForm.Controls.Add(tb);
            historyForm.Shown += (s, e) => { tb.SelectionStart = 0; tb.SelectionLength = 0; };
            historyForm.Show();
        }

        // ---------- utilitaires ----------

        int S(float v) { return (int)Math.Round(v * scale); }
        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }
        static int Measure(IDeviceContext g, string s, Font f) { return TextRenderer.MeasureText(g, s, f, Size.Empty, TF).Width; }
        static void Push(float[] a, float v) { Array.Copy(a, 1, a, 0, a.Length - 1); a[a.Length - 1] = v; }

        static GraphicsPath RoundRect(Rectangle r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static Icon LoadAppIcon()
        {
            try
            {
                using (Stream s = typeof(MonitorForm).Assembly.GetManifestResourceStream("NetMonitor.ico"))
                    if (s != null) return new Icon(s, SystemInformation.SmallIconSize);
            }
            catch { }
            // Icône de secours dessinée à la volée
            int sz = Math.Max(16, SystemInformation.SmallIconSize.Width);
            using (var bmp = new Bitmap(sz, sz))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    float u = sz / 16f;
                    using (var b = new SolidBrush(CBg)) g.FillRectangle(b, 0, 0, sz, sz);
                    using (var b = new SolidBrush(CDown))
                        g.FillPolygon(b, new[] { new PointF(1 * u, 8 * u), new PointF(7 * u, 8 * u), new PointF(4 * u, 14 * u) });
                    using (var b = new SolidBrush(CUp))
                        g.FillPolygon(b, new[] { new PointF(9 * u, 8 * u), new PointF(15 * u, 8 * u), new PointF(12 * u, 2 * u) });
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    // -----------------------------------------------------------------
    //  Lecture des compteurs des cartes réseau
    // -----------------------------------------------------------------
    sealed class NetSampler
    {
        sealed class Prev { public long Rx, Tx; }

        readonly Dictionary<string, Prev> prev = new Dictionary<string, Prev>();
        readonly Stopwatch clock = Stopwatch.StartNew();
        List<NetworkInterface> active = new List<NetworkInterface>();
        double lastT = -1, lastRefresh = -100;

        public string Selection = "auto";
        public string Name, Ip;
        public long LinkBps;
        public bool IsWifi;
        public int ActiveCount;

        public void ForceRefresh() { lastRefresh = -100; }

        public void Sample(out double rxRate, out double txRate, out long dRx, out long dTx)
        {
            double now = clock.Elapsed.TotalSeconds;
            if (now - lastRefresh >= 5) { lastRefresh = now; Refresh(); }

            dRx = 0;
            dTx = 0;
            var seen = new HashSet<string>();
            foreach (NetworkInterface n in active)
            {
                long rx, tx;
                try
                {
                    IPInterfaceStatistics st = n.GetIPStatistics();
                    rx = st.BytesReceived;
                    tx = st.BytesSent;
                }
                catch { continue; }
                seen.Add(n.Id);
                Prev p;
                if (prev.TryGetValue(n.Id, out p))
                {
                    long a = rx - p.Rx, b = tx - p.Tx;
                    if (a > 0) dRx += a;      // un compteur qui repart à zéro est ignoré
                    if (b > 0) dTx += b;
                    p.Rx = rx;
                    p.Tx = tx;
                }
                else prev[n.Id] = new Prev { Rx = rx, Tx = tx };
            }
            foreach (string k in prev.Keys.Where(x => !seen.Contains(x)).ToList()) prev.Remove(k);

            double dt = lastT < 0 ? 1 : now - lastT;
            lastT = now;
            if (dt < 0.2) dt = 0.2;
            rxRate = dRx / dt;
            txRate = dTx / dt;
        }

        void Refresh()
        {
            NetworkInterface[] all;
            try { all = NetworkInterface.GetAllNetworkInterfaces(); }
            catch { all = new NetworkInterface[0]; }

            var list = new List<NetworkInterface>();
            if (Selection != "auto")
                foreach (NetworkInterface n in all)
                    if (n.Id == Selection && IsUsable(n)) list.Add(n);

            if (list.Count == 0)
            {
                // Auto : les cartes qui ont une passerelle (= qui mènent à Internet),
                // en écartant les cartes virtuelles (WSL, Docker, Hyper-V, VPN…) pour ne pas compter deux fois.
                foreach (NetworkInterface n in all)
                    if (IsUsable(n) && HasGateway(n) && !LooksVirtual(n)) list.Add(n);
                if (list.Count == 0)
                    foreach (NetworkInterface n in all)
                        if (IsUsable(n) && HasGateway(n)) list.Add(n);
            }
            list.Sort((a, b) => Rank(a).CompareTo(Rank(b)));
            active = list;
            ActiveCount = list.Count;

            if (list.Count > 0)
            {
                NetworkInterface n = list[0];
                Name = n.Name;
                IsWifi = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                try { LinkBps = n.Speed; } catch { LinkBps = 0; }
                Ip = FirstIPv4(n);
            }
            else
            {
                Name = null;
                Ip = null;
                LinkBps = 0;
                IsWifi = false;
            }
        }

        public static List<NetworkInterface> Candidates()
        {
            var list = new List<NetworkInterface>();
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                    if (IsUsable(n)) list.Add(n);
            }
            catch { }
            list.Sort((a, b) => Rank(a).CompareTo(Rank(b)));
            return list;
        }

        static bool IsUsable(NetworkInterface n)
        {
            return n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel;
        }

        static int Rank(NetworkInterface n)
        {
            switch (n.NetworkInterfaceType)
            {
                case NetworkInterfaceType.Ethernet:
                case NetworkInterfaceType.GigabitEthernet:
                case NetworkInterfaceType.FastEthernetT:
                    return LooksVirtual(n) ? 3 : 0;
                case NetworkInterfaceType.Wireless80211:
                    return 1;
                default:
                    return 2;
            }
        }

        static readonly string[] VirtualWords = {
            "virtual", "hyper-v", "vethernet", "vmware", "virtualbox", "tap-", "wireguard", "tailscale",
            "zerotier", "npcap", "loopback", "pseudo", "wsl", "docker", "vpn", "teredo", "isatap"
        };

        static bool LooksVirtual(NetworkInterface n)
        {
            string d = ((n.Description ?? "") + " " + (n.Name ?? "")).ToLowerInvariant();
            foreach (string w in VirtualWords) if (d.Contains(w)) return true;
            return false;
        }

        static bool HasGateway(NetworkInterface n)
        {
            try
            {
                foreach (GatewayIPAddressInformation g in n.GetIPProperties().GatewayAddresses)
                {
                    IPAddress a = g.Address;
                    if (a == null || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any)) continue;
                    return true;
                }
            }
            catch { }
            return false;
        }

        static string FirstIPv4(NetworkInterface n)
        {
            try
            {
                foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork) return u.Address.ToString();
            }
            catch { }
            return null;
        }
    }

    // -----------------------------------------------------------------
    //  Ping en arrière-plan (toutes les 2 s)
    // -----------------------------------------------------------------
    sealed class PingWorker
    {
        readonly object sync = new object();
        readonly Queue<int> hist = new Queue<int>();   // -1 = pas de réponse
        int busy;

        public void Kick(string host)
        {
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                int ms = -1;
                try
                {
                    using (var p = new Ping())
                    {
                        PingReply r = p.Send(host, 1500);
                        if (r.Status == IPStatus.Success) ms = (int)r.RoundtripTime;
                    }
                }
                catch { }
                lock (sync)
                {
                    hist.Enqueue(ms);
                    while (hist.Count > 20) hist.Dequeue();
                }
                Interlocked.Exchange(ref busy, 0);
            });
        }

        public void Read(out int last, out int lossPct, out int recentFails, out int count)
        {
            lock (sync)
            {
                int[] a = hist.ToArray();
                count = a.Length;
                last = count > 0 ? a[count - 1] : -1;
                int fails = a.Count(v => v < 0);
                lossPct = count > 0 ? (int)Math.Round(100.0 * fails / count) : 0;
                recentFails = 0;
                for (int i = count - 1; i >= 0 && a[i] < 0; i--) recentFails++;
            }
        }
    }

    // -----------------------------------------------------------------
    //  Nom du Wi-Fi et force du signal (via netsh, toutes les 10 s)
    // -----------------------------------------------------------------
    sealed class WifiWorker
    {
        readonly object sync = new object();
        string ssid;
        int signal = -1;
        int busy;

        public void Kick()
        {
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string s = null;
                int sig = -1;
                try
                {
                    var psi = new ProcessStartInfo("netsh", "wlan show interfaces");
                    psi.UseShellExecute = false;
                    psi.RedirectStandardOutput = true;
                    psi.CreateNoWindow = true;
                    try { psi.StandardOutputEncoding = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
                    catch { }
                    using (Process p = Process.Start(psi))
                    {
                        string o = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(3000);
                        Match m1 = Regex.Match(o, @"^[ \t]*SSID[ \t]*:[ \t]*([^\r\n]*?)[ \t]*\r?$", RegexOptions.Multiline);
                        if (m1.Success && m1.Groups[1].Value.Length > 0) s = m1.Groups[1].Value;
                        Match m2 = Regex.Match(o, @"^[ \t]*Signal[ \t]*:[ \t]*(\d+)", RegexOptions.Multiline);
                        if (m2.Success) sig = int.Parse(m2.Groups[1].Value, CultureInfo.InvariantCulture);
                    }
                }
                catch { }
                lock (sync) { ssid = s; signal = sig; }
                Interlocked.Exchange(ref busy, 0);
            });
        }

        public void Clear() { lock (sync) { ssid = null; signal = -1; } }

        public void Read(out string s, out int sig) { lock (sync) { s = ssid; sig = signal; } }
    }

    // -----------------------------------------------------------------
    //  Test de débit descendant (serveurs Cloudflare, ~8 s maximum)
    // -----------------------------------------------------------------
    sealed class SpeedTest
    {
        const string Url = "https://speed.cloudflare.com/__down?bytes=25000000";
        const double Duration = 8.0, Warmup = 1.0;
        const long MaxBytes = 300L * 1024 * 1024;

        volatile bool running;
        volatile string status;
        public double LastBps = -1;     // octets par seconde
        public DateTime LastAt, StatusAt;
        public double LiveBps;

        public bool Running { get { return running; } }
        public string Status { get { return status; } }

        public void Start()
        {
            if (running) return;
            running = true;
            status = null;
            LiveBps = 0;
            var t = new Thread(Run);
            t.IsBackground = true;
            t.Start();
        }

        void Run()
        {
            long total = 0, warmBytes = 0;
            double warmT = -1;
            Exception err = null;
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var buf = new byte[128 * 1024];
                int requests = 0;
                while (sw.Elapsed.TotalSeconds < Duration && total < MaxBytes && requests < 40)
                {
                    requests++;
                    var req = (HttpWebRequest)WebRequest.Create(Url);
                    req.UserAgent = "NetMonitor/1.0";
                    req.Timeout = 8000;
                    req.ReadWriteTimeout = 8000;
                    HttpWebResponse resp = null;
                    Stream s = null;
                    bool complete = false;
                    try
                    {
                        resp = (HttpWebResponse)req.GetResponse();
                        s = resp.GetResponseStream();
                        while (true)
                        {
                            int n = s.Read(buf, 0, buf.Length);
                            if (n <= 0) { complete = true; break; }
                            total += n;
                            double t = sw.Elapsed.TotalSeconds;
                            if (warmT < 0 && t >= Warmup) { warmT = t; warmBytes = total; }
                            if (t > 0.3) LiveBps = total / t;
                            if (t >= Duration || total >= MaxBytes) break;
                        }
                    }
                    finally
                    {
                        if (!complete) { try { req.Abort(); } catch { } }   // évite de vider le reste du fichier
                        try { if (s != null) s.Close(); } catch { }
                        try { if (resp != null) resp.Close(); } catch { }
                    }
                }
            }
            catch (Exception ex) { err = ex; }

            double el = sw.Elapsed.TotalSeconds;
            if (total < 256 * 1024)
            {
                status = "Test impossible (speed.cloudflare.com injoignable)";
                StatusAt = DateTime.Now;
                if (err != null) Log.Write(err);
            }
            else
            {
                double bps = (warmT > 0 && el - warmT > 0.5) ? (total - warmBytes) / (el - warmT) : total / Math.Max(el, 0.1);
                LastBps = bps;
                LastAt = DateTime.Now;
            }
            running = false;
        }
    }

    // -----------------------------------------------------------------
    //  Consommation par jour (fichier CSV dans %APPDATA%\NetMonitor)
    // -----------------------------------------------------------------
    sealed class UsageStore
    {
        readonly SortedDictionary<string, long[]> days = new SortedDictionary<string, long[]>(StringComparer.Ordinal);
        bool dirty;

        static string FilePath { get { return Path.Combine(AppPaths.Dir, "consommation.csv"); } }
        static string Key(DateTime d) { return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }

        public void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    string[] p = line.Split(';');
                    long rx, tx;
                    if (p.Length >= 3 && p[0].Length == 10
                        && long.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out rx)
                        && long.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out tx))
                        days[p[0]] = new[] { rx, tx };
                }
            }
            catch (Exception ex) { Log.Write(ex); }
        }

        public void Add(long rx, long tx)
        {
            if (rx == 0 && tx == 0) return;
            string k = Key(DateTime.Now);
            long[] v;
            if (!days.TryGetValue(k, out v)) { v = new long[2]; days[k] = v; }
            v[0] += rx;
            v[1] += tx;
            dirty = true;
        }

        public long[] Day(DateTime d)
        {
            long[] v;
            return days.TryGetValue(Key(d), out v) ? v : new long[2];
        }

        public long[] Month(DateTime d)
        {
            string pre = d.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var r = new long[2];
            foreach (KeyValuePair<string, long[]> kv in days)
                if (kv.Key.StartsWith(pre, StringComparison.Ordinal)) { r[0] += kv.Value[0]; r[1] += kv.Value[1]; }
            return r;
        }

        public IEnumerable<KeyValuePair<string, long[]>> All() { return days; }

        public void Save()
        {
            if (!dirty) return;
            try
            {
                Directory.CreateDirectory(AppPaths.Dir);
                string cutoff = Key(DateTime.Now.AddDays(-400));
                var lines = new List<string>();
                lines.Add("date;recu_octets;envoye_octets");
                foreach (KeyValuePair<string, long[]> kv in days)
                    if (string.CompareOrdinal(kv.Key, cutoff) >= 0)
                        lines.Add(kv.Key + ";" + kv.Value[0].ToString(CultureInfo.InvariantCulture) + ";" +
                                  kv.Value[1].ToString(CultureInfo.InvariantCulture));
                string tmp = FilePath + ".tmp";
                File.WriteAllLines(tmp, lines.ToArray());
                File.Copy(tmp, FilePath, true);
                File.Delete(tmp);
                dirty = false;
            }
            catch (Exception ex) { Log.Write(ex); }
        }
    }

    // -----------------------------------------------------------------
    //  Paramètres (fichier parametres.ini dans %APPDATA%\NetMonitor)
    // -----------------------------------------------------------------
    sealed class Settings
    {
        public int X = int.MinValue, Y = int.MinValue, Opacity = 92;
        public bool TopMost = true, Compact = false, Bits = true, Hidden = false, HintShown = false;
        public string Iface = "auto", PingHost = "1.1.1.1";

        static string FilePath { get { return Path.Combine(AppPaths.Dir, "parametres.ini"); } }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string raw in File.ReadAllLines(FilePath))
                {
                    int i = raw.IndexOf('=');
                    if (i <= 0 || raw.TrimStart().StartsWith("#")) continue;
                    string k = raw.Substring(0, i).Trim().ToLowerInvariant();
                    string v = raw.Substring(i + 1).Trim();
                    switch (k)
                    {
                        case "x": s.X = Int(v, s.X); break;
                        case "y": s.Y = Int(v, s.Y); break;
                        case "opacite": s.Opacity = Int(v, s.Opacity); break;
                        case "premier_plan": s.TopMost = Bool(v, s.TopMost); break;
                        case "compact": s.Compact = Bool(v, s.Compact); break;
                        case "bits": s.Bits = Bool(v, s.Bits); break;
                        case "cache": s.Hidden = Bool(v, s.Hidden); break;
                        case "astuce_vue": s.HintShown = Bool(v, s.HintShown); break;
                        case "interface": if (v.Length > 0) s.Iface = v; break;
                        case "ping_hote": if (v.Length > 0) s.PingHost = v; break;
                    }
                }
            }
            catch (Exception ex) { Log.Write(ex); }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(AppPaths.Dir);
                File.WriteAllLines(FilePath, new[] {
                    "# NetMonitor - parametres (ping_hote est modifiable a la main)",
                    "x=" + X.ToString(CultureInfo.InvariantCulture),
                    "y=" + Y.ToString(CultureInfo.InvariantCulture),
                    "opacite=" + Opacity.ToString(CultureInfo.InvariantCulture),
                    "premier_plan=" + (TopMost ? "1" : "0"),
                    "compact=" + (Compact ? "1" : "0"),
                    "bits=" + (Bits ? "1" : "0"),
                    "cache=" + (Hidden ? "1" : "0"),
                    "astuce_vue=" + (HintShown ? "1" : "0"),
                    "interface=" + Iface,
                    "ping_hote=" + PingHost
                });
            }
            catch (Exception ex) { Log.Write(ex); }
        }

        static int Int(string v, int def)
        {
            int r;
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out r) ? r : def;
        }

        static bool Bool(string v, bool def)
        {
            if (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
            if (v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            return def;
        }
    }

    // -----------------------------------------------------------------
    //  Démarrage avec Windows (clé Run de l'utilisateur, sans droits admin)
    // -----------------------------------------------------------------
    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "NetMonitor";

        public static bool IsOn()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(ValueName) != null;
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(ValueName, "\"" + Application.ExecutablePath + "\" --demarrage");
                    else k.DeleteValue(ValueName, false);
                }
            }
            catch (Exception ex) { Log.Write(ex); }
        }
    }

    // -----------------------------------------------------------------
    //  Mise en forme des nombres (à la française : 12,5 Mb/s)
    // -----------------------------------------------------------------
    static class Fmt
    {
        public static readonly CultureInfo Fr = new CultureInfo("fr-FR");

        static string N(double v, string f) { return v.ToString(f, Fr); }

        public static string Speed(double bytesPerSec, bool bits)
        {
            if (bytesPerSec < 0 || double.IsNaN(bytesPerSec)) bytesPerSec = 0;
            if (bits)
            {
                double b = bytesPerSec * 8;
                if (b < 1e6) { double k = b / 1e3; return N(k, k < 10 ? "0.0" : "0") + " kb/s"; }
                if (b < 1e9) { double m = b / 1e6; return N(m, m < 10 ? "0.00" : (m < 100 ? "0.0" : "0")) + " Mb/s"; }
                return N(b / 1e9, "0.00") + " Gb/s";
            }
            double ko = bytesPerSec / 1024;
            if (ko < 1024) return N(ko, ko < 10 ? "0.0" : "0") + " Ko/s";
            double mo = ko / 1024;
            if (mo < 1024) return N(mo, mo < 10 ? "0.00" : (mo < 100 ? "0.0" : "0")) + " Mo/s";
            return N(mo / 1024, "0.00") + " Go/s";
        }

        public static string Size(long bytes)
        {
            double v = bytes;
            if (v < 1024) return N(v, "0") + " o";
            v /= 1024;
            if (v < 1024) return N(v, v < 100 ? "0.0" : "0") + " Ko";
            v /= 1024;
            if (v < 1024) return N(v, v < 100 ? "0.0" : "0") + " Mo";
            v /= 1024;
            if (v < 1024) return N(v, v < 100 ? "0.00" : "0.0") + " Go";
            return N(v / 1024, "0.00") + " To";
        }

        public static string Link(long bps)
        {
            if (bps <= 0 || bps > 400000000000L) return null;
            if (bps >= 1000000000L) return N(bps / 1e9, "0.#") + " Gb/s";
            return N(bps / 1e6, "0") + " Mb/s";
        }
    }

    static class AppPaths
    {
        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetMonitor"); }
        }
    }

    static class Log
    {
        public static void Write(Exception ex)
        {
            if (ex == null) return;
            try
            {
                Directory.CreateDirectory(AppPaths.Dir);
                string f = Path.Combine(AppPaths.Dir, "erreurs.log");
                if (File.Exists(f) && new FileInfo(f).Length > 512 * 1024) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + ex + Environment.NewLine);
            }
            catch { }
        }
    }

    static class Native
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hWnd, int attr, ref int value, int size);

        public static void SetTop(IntPtr h, bool top)
        {
            // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
            try { SetWindowPos(h, new IntPtr(top ? -1 : -2), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); } catch { }
        }

        public static void RoundCorners(IntPtr h)
        {
            // Coins arrondis sous Windows 11 (ignoré sous Windows 10)
            try { int pref = 2; DwmSetWindowAttribute(h, 33, ref pref, 4); } catch { }
        }
    }
}
