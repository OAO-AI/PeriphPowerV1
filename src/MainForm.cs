using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PeriphPower
{
    /// <summary>
    /// Widget-style panel modeled on reference image 2: compact light panel,
    /// title row with gear / refresh / close buttons, at most TWO device cards
    /// per page (one is allowed), vertical gradient battery glyph, quiet footer.
    /// Settings start collapsed and open from the gear icon.
    /// Dragging is ONLY possible in the title row (and the area above it).
    /// No runtime network lookup is performed anywhere in this build.
    /// </summary>
    internal sealed class MainForm : Form
    {
        public event Action RefreshRequested;
        public event Action SettingsChanged;
        public event Action<string> ApproveRequested;
        public event Action<PowerDevice, Point> CardMenuRequested;

        private const int PanelW = 470;
        private const int PadX = 16;
        private const int TopPad = 12;
        private const int HeaderH = 46;
        private const int CardGap = 12;
        private const int CardH = 168;
        private const int CardsPerPage = 2;
        private const int SettingsH = 176;
        private const int HiddenRowH = 26;
        private const int FooterH = 30;
        private const int BottomPad = 10;

        private const int HRefresh = 1;
        private const int HClose = 2;
        private const int HGear = 3;
        private const int HPosition = 10;
        private const int HInterval = 11;
        private const int HThreshold = 12;
        private const int HAutoStart = 13;
        private const int HHiddenToggle = 14;
        private const int HPrev = 20;
        private const int HNext = 21;
        private const int HApprove0 = 30;
        private const int HApprove1 = 31;
        private const int HUnhideBase = 40;

        private readonly Rectangle[] hits = new Rectangle[72];
        private List<PowerDevice> devices = new List<PowerDevice>();
        private List<HiddenEntry> hiddenList = new List<HiddenEntry>();
        private AppSettings settings;
        private DateTime updated = DateTime.Now;
        private DateTime ignoreClicksUntil = DateTime.MinValue;
        private DateTime ignoreDeactivateUntil = DateTime.MinValue;
        private DateTime lastDragEnd = DateTime.MinValue;
        private DateTime statusUntil = DateTime.MinValue;
        private string statusMessage = "";
        private int hover = -1;
        private int page;
        private Region shape;
        private float scale = 1f;
        private bool dragging;
        private bool dragMoved;
        private Point dragStart;
        private Point dragOrigin;
        // While a card's right-click menu is open the panel must stay visible.
        public bool SuppressAutoHide;

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        private static float DpiScaleOf(IntPtr hwnd)
        {
            // The manifest declares per-monitor-v2 awareness, so the scale has
            // to come from the window it is actually shown on; GetDpiForSystem
            // reports the logon monitor and was wrong on mixed-DPI setups.
            try { return GetDpiForWindow(hwnd) / 96f; }
            catch (Exception) { }
            try { return GetDpiForSystem() / 96f; }
            catch (Exception) { return 1f; }
        }

        public MainForm(AppSettings settings)
        {
            this.settings = settings;
            try { scale = DpiScaleOf(Handle); } catch (Exception) { scale = 1f; }
            if (scale < 1f) scale = 1f;
            if (scale > 3f) scale = 3f;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            BackColor = Theme.PanelBg;
            Text = "外设电量";
            MinimumSize = new Size((int)(PanelW * scale), (int)(160 * scale));
            Deactivate += delegate(object s, EventArgs e)
            {
                if (DateTime.Now < ignoreDeactivateUntil || dragging || SuppressAutoHide) return;
                Hide();
            };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                return cp;
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Hide(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            scale = e.DeviceDpiNew / 96f;
            if (scale < 1f) scale = 1f;
            if (scale > 3f) scale = 3f;
            UpdateShape(true);
            Invalidate();
        }

        public void SetState(List<PowerDevice> list, DateTime time, AppSettings cfg)
        {
            devices = list ?? new List<PowerDevice>();
            hiddenList = HiddenDevices.GetAll();
            updated = time;
            settings = cfg;
            if (page >= PageCount()) page = PageCount() - 1;
            if (page < 0) page = 0;
            UpdateShape(false);
            if (Visible) Invalidate();
        }

        public void ShowStatus(string message)
        {
            statusMessage = message ?? "";
            statusUntil = DateTime.Now.AddSeconds(30);
            Invalidate();
        }

        public void ShowNearTray()
        {
            ignoreClicksUntil = DateTime.Now.AddMilliseconds(300);
            SyncScale();
            UpdateShape(false);
            Location = ComputeLocation();
            Show();
            Activate();
            // A per-monitor-v2 window reports the new DPI only once it lands on the
            // target monitor, so the size measured above can be stale on mixed-DPI
            // setups. Re-read it, resize in place and re-fit inside the screen.
            if (SyncScale()) UpdateShape(true);
            Location = FitOnScreen(Location);
            Invalidate();
        }

        // Re-reads the DPI of the monitor the window is currently on. Returns true
        // when the scale actually changed (the caller must re-shape).
        private bool SyncScale()
        {
            float actual;
            try { actual = DpiScaleOf(Handle); } catch (Exception) { return false; }
            if (actual < 1f) actual = 1f;
            if (actual > 3f) actual = 3f;
            if (Math.Abs(actual - scale) < 0.01f) return false;
            scale = actual;
            return true;
        }

        private Point ComputeLocation()
        {
            // "任务栏同排" always refers to the tray, which lives on the PRIMARY
            // monitor, so a wake-up triggered from another screen (double-clicking
            // the exe raises the single-instance signal) no longer pops up there.
            Screen primary = Screen.PrimaryScreen;
            Rectangle wa = primary.WorkingArea;
            Size size = Size;

            if (settings.DisplayPosition == 1 && settings.PanelX >= 0 && settings.PanelY >= 0)
            {
                Point saved = new Point(settings.PanelX, settings.PanelY);
                // Use the screen that actually holds the remembered point, so a panel
                // parked on a second monitor stays there.
                Rectangle target = Screen.FromPoint(saved).WorkingArea;
                Rectangle want = new Rectangle(saved, size);
                if (target.Contains(want)) return saved;
                // Otherwise pull it back inside: a resolution or DPI change, or an
                // unplugged monitor, used to leave only a sliver of the panel visible.
                return ClampInto(want, target).Location;
            }

            if (settings.DisplayPosition == 2)
            {
                Rectangle want = new Rectangle(
                    wa.Left + (wa.Width - size.Width) / 2,
                    wa.Top + (wa.Height - size.Height) / 2,
                    size.Width, size.Height);
                return ClampInto(want, wa).Location;
            }

            return TrayAnchor(primary, size);
        }

        // Sits the panel in the taskbar corner, following the taskbar wherever it
        // is docked instead of assuming bottom-right.
        private static Point TrayAnchor(Screen s, Size size)
        {
            return TrayAnchor(s.Bounds, s.WorkingArea, size);
        }

        // Kept pure so every taskbar dock position can be checked without moving
        // the real taskbar.
        private static Point TrayAnchor(Rectangle b, Rectangle wa, Size size)
        {
            const int gap = 12;
            Rectangle want;
            if (wa.Top > b.Top)                 // taskbar on top
                want = new Rectangle(wa.Right - size.Width - gap, wa.Top + gap, size.Width, size.Height);
            else if (wa.Left > b.Left)          // taskbar on the left
                want = new Rectangle(wa.Left + gap, wa.Bottom - size.Height - gap, size.Width, size.Height);
            else if (wa.Right < b.Right)        // taskbar on the right
                want = new Rectangle(wa.Right - size.Width - gap, wa.Bottom - size.Height - gap, size.Width, size.Height);
            else                                // bottom, or auto-hidden (no reserved strip)
                want = new Rectangle(wa.Right - size.Width - gap, wa.Bottom - size.Height - gap, size.Width, size.Height);
            return ClampInto(want, wa).Location;
        }

        private static Rectangle ClampInto(Rectangle win, Rectangle area)
        {
            int x = win.X;
            int y = win.Y;
            if (win.Width >= area.Width) x = area.Left;
            else x = Math.Max(area.Left, Math.Min(area.Right - win.Width, x));
            if (win.Height >= area.Height) y = area.Top;
            else y = Math.Max(area.Top, Math.Min(area.Bottom - win.Height, y));
            return new Rectangle(x, y, win.Width, win.Height);
        }

        // Re-fits the window on whatever screen it ended up on.
        private Point FitOnScreen(Point loc)
        {
            Rectangle area = Screen.FromRectangle(new Rectangle(loc, Size)).WorkingArea;
            return ClampInto(new Rectangle(loc, Size), area).Location;
        }

        private int PageCount()
        {
            return Math.Max(1, (devices.Count + CardsPerPage - 1) / CardsPerPage);
        }

        private List<PowerDevice> PageDevices()
        {
            List<PowerDevice> result = new List<PowerDevice>();
            int start = page * CardsPerPage;
            for (int i = start; i < devices.Count && i < start + CardsPerPage; i++) result.Add(devices[i]);
            return result;
        }

        private Theme.Gradient LowestState()
        {
            int min = 101;
            Theme.Gradient grad = new Theme.Gradient(Theme.BrandA, Theme.BrandB);
            foreach (PowerDevice d in devices)
            {
                if (!d.Connected || !d.LevelKnown || d.Candidate) continue;
                if (d.Level < min)
                {
                    min = d.Level;
                    grad = Theme.State(d, settings.Threshold);
                }
            }
            return grad;
        }

        private int SettingsHeight()
        {
            int h = SettingsH;
            if (settings.ShowHiddenList && hiddenList.Count > 0)
                h += 6 + hiddenList.Count * HiddenRowH;
            return h;
        }

        private int ContentHeight()
        {
            int h = TopPad + HeaderH + 10 + CardH + 10;
            if (settings.ShowSettings) h += SettingsHeight() + 8;
            h += FooterH + BottomPad;
            return h;
        }

        private void UpdateShape(bool keepBottom)
        {
            int oldBottom = (keepBottom && Visible) ? Bottom : 0;
            Size = new Size((int)Math.Round(PanelW * scale), (int)Math.Round(ContentHeight() * scale));
            if (oldBottom > 0) Top = oldBottom - Height;
            Region old = shape;
            using (GraphicsPath path = Theme.Rounded(new Rectangle(0, 0, Width, Height), (int)Math.Round(20 * scale)))
                shape = new Region(path);
            Region = shape;
            if (old != null) old.Dispose();
        }

        private static void DrawText(Graphics g, string s, Font f, Color c, Point p)
        {
            using (SolidBrush b = new SolidBrush(c)) g.DrawString(s, f, b, p);
        }

        private static void DrawText(Graphics g, string s, Font f, Color c, Rectangle r, StringFormat sf)
        {
            using (SolidBrush b = new SolidBrush(c)) g.DrawString(s, f, b, r, sf);
        }

        // StringFormat wraps a GDI+ native handle and has NO finalizer, so one
        // per paint frame leaked handles until GDI+ exhausted and clr.dll faulted
        // after a few hours. All call sites use line=Center with one of three
        // alignments; cache those immutable instances once for the process.
        private static readonly StringFormat SfNearCenter = MakeEllipsis(StringAlignment.Near, StringAlignment.Center);
        private static readonly StringFormat SfCenterCenter = MakeEllipsis(StringAlignment.Center, StringAlignment.Center);
        private static readonly StringFormat SfFarCenter = MakeEllipsis(StringAlignment.Far, StringAlignment.Center);

        private static StringFormat MakeEllipsis(StringAlignment align, StringAlignment line)
        {
            StringFormat sf = new StringFormat();
            sf.Alignment = align;
            sf.LineAlignment = line;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            sf.FormatFlags = StringFormatFlags.NoWrap;
            return sf;
        }

        private static StringFormat Ellipsis(StringAlignment align, StringAlignment line)
        {
            if (line == StringAlignment.Center)
            {
                if (align == StringAlignment.Near) return SfNearCenter;
                if (align == StringAlignment.Center) return SfCenterCenter;
                if (align == StringAlignment.Far) return SfFarCenter;
            }
            return MakeEllipsis(align, line);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Theme.PanelBg);
            g.ScaleTransform(scale, scale);

            for (int i = 0; i < hits.Length; i++) hits[i] = Rectangle.Empty;

            int h = ContentHeight();
            // Panel background follows the LOWEST battery device's status colour,
            // tinted with white (confirmed: 82%) as a soft vertical gradient.
            Theme.Gradient state = LowestState();
            int tint = settings.PanelTint;
            Color tintTop = Theme.Tint(state.A, tint);
            Color tintBottom = Theme.Tint(state.B, Math.Min(99, tint + 6));
            Color edgeOuter = Theme.Tint(state.A, 32);
            Color edgeInner = Theme.Tint(state.A, 72);
            // Uniform rim: stacked FILLED rounded rects instead of DrawPath.
            // Anti-aliasing dilutes a thin stroked path on diagonal corner arcs,
            // making corners look faded; solid fills keep the rim width equal
            // all the way around, including the rounded corners.
            Theme.FillRounded(g, new Rectangle(0, 0, PanelW, h), 18, edgeOuter);
            Theme.FillRounded(g, new Rectangle(2, 2, PanelW - 4, h - 4), 16, edgeInner);
            Rectangle innerR = new Rectangle(3, 3, PanelW - 6, h - 6);
            using (GraphicsPath innerPath = Theme.Rounded(innerR, 15))
            using (LinearGradientBrush wash = new LinearGradientBrush(
                innerR, tintTop, tintBottom, LinearGradientMode.ForwardDiagonal))
            {
                g.FillPath(wash, innerPath);
            }

            DrawHeader(g, TopPad);
            int y = TopPad + HeaderH + 10;
            DrawCards(g, y);
            y += CardH + 10;
            if (settings.ShowSettings)
            {
                int sh = SettingsHeight();
                DrawSettings(g, new Rectangle(PadX, y, PanelW - PadX * 2, sh));
                y += sh + 8;
            }
            DrawFooter(g, y);
        }

        private void DrawHeader(Graphics g, int y)
        {
            string title = (DateTime.Now < statusUntil && statusMessage.Length > 0)
                ? statusMessage : "外设电量";
            DrawText(g, title, Theme.FTitle, Theme.TextMain,
                new Rectangle(PadX, y + 2, 230, 30), Ellipsis(StringAlignment.Near, StringAlignment.Center));

            Rectangle closeR = new Rectangle(PanelW - PadX - 30, y + 8, 30, 30);
            Rectangle refreshR = new Rectangle(closeR.X - 8 - 76, y + 8, 76, 30);
            Rectangle gearR = new Rectangle(refreshR.X - 8 - 76, y + 8, 76, 30);
            Theme.DrawPillButton(g, gearR, "设置", hover == HGear, settings.ShowSettings);
            Theme.DrawPillButton(g, refreshR, "立即刷新", hover == HRefresh, false);
            Theme.DrawPillButton(g, closeR, "", hover == HClose, false);
            Theme.DrawCloseGlyph(g, closeR, hover == HClose ? Theme.LowA : Theme.TextSub);
            hits[HGear] = gearR;
            hits[HRefresh] = refreshR;
            hits[HClose] = closeR;
        }

        private void DrawCards(Graphics g, int y)
        {
            int full = PanelW - PadX * 2;
            int cardW = (full - CardGap) / 2;
            List<PowerDevice> list = PageDevices();

            if (list.Count == 0)
            {
                Rectangle empty = new Rectangle(PadX, y, full, CardH);
                Theme.FillRounded(g, empty, 14, Color.White);
                Theme.OutlineRounded(g, empty, 14, Theme.CardBorder, 1f);
                DrawText(g, "当前没有已连接的设备", Theme.FModel, Theme.TextMain,
                    new Rectangle(empty.X + 16, empty.Y + 56, empty.Width - 32, 24),
                    Ellipsis(StringAlignment.Center, StringAlignment.Center));
                DrawText(g, "连接蓝牙外设或插入 2.4G 接收器后刷新", Theme.FSmall, Theme.TextSub,
                    new Rectangle(empty.X + 16, empty.Y + 84, empty.Width - 32, 20),
                    Ellipsis(StringAlignment.Center, StringAlignment.Center));
                return;
            }

            for (int i = 0; i < list.Count; i++)
            {
                Rectangle card;
                if (list.Count == 1) card = new Rectangle(PadX, y, full, CardH);
                else card = new Rectangle(PadX + i * (cardW + CardGap), y, cardW, CardH);
                DrawCard(g, card, list[i], i);
            }
        }

        private void DrawCard(Graphics g, Rectangle card, PowerDevice d, int index)
        {
            Theme.Gradient grad = Theme.State(d, settings.Threshold);
            Theme.FillRounded(g, card, 14, Color.White);
            Theme.OutlineRounded(g, card, 14, Theme.CardBorder, 1f);

            Rectangle icon = new Rectangle(card.X + 14, card.Y + 12, 18, 18);
            Theme.FillRounded(g, icon, 5, Theme.Mix(grad.A, Color.White, 0.88));
            Theme.DrawDeviceIcon(g, icon, d.Kind, grad.A);
            DrawText(g, string.IsNullOrEmpty(d.Vendor) ? "设备" : d.Vendor, Theme.FVendor, Theme.TextSub,
                new Rectangle(card.X + 38, card.Y + 10, card.Width - 50, 15),
                Ellipsis(StringAlignment.Near, StringAlignment.Center));
            DrawText(g, string.IsNullOrEmpty(d.Model) ? d.Name : d.Model, Theme.FModel, Theme.TextMain,
                new Rectangle(card.X + 38, card.Y + 24, card.Width - 50, 18),
                Ellipsis(StringAlignment.Near, StringAlignment.Center));

            Rectangle pctR = new Rectangle(card.X + 14, card.Y + 48, Math.Max(90, card.Width - 70), 52);
            if (d.Candidate)
            {
                DrawText(g, "待确认", Theme.FSection, Theme.MidA, pctR,
                    Ellipsis(StringAlignment.Near, StringAlignment.Center));
            }
            else if (d.LevelKnown)
            {
                Theme.GradientText(g, d.Level + "%", Theme.FBigPct, pctR, grad,
                    Ellipsis(StringAlignment.Near, StringAlignment.Center));
            }
            else
            {
                DrawText(g, "未提供", Theme.FPctSmall, Theme.TextFaint, pctR,
                    Ellipsis(StringAlignment.Near, StringAlignment.Center));
            }

            Rectangle battery = new Rectangle(card.Right - 40, card.Y + 48, 24, 46);
            Theme.DrawVerticalBattery(g, battery, d.Level, d.LevelKnown && !d.Candidate, grad);

            string status;
            if (d.Candidate) status = "检测到候选读数";
            else if (d.Frozen) status = "读数暂停 · 请唤醒设备";
            else if (!d.LevelKnown && d.Passive) status = "等待上报 · 请唤醒设备";
            else if (d.Charging) status = "充电中";
            else status = "已连接";
            DrawText(g, status, Theme.FSmall,
                (d.Candidate || d.Frozen) ? Theme.MidA : Theme.GreenDeep,
                new Rectangle(card.X + 14, card.Y + 98, card.Width - 28, 18),
                Ellipsis(StringAlignment.Near, StringAlignment.Center));

            if (d.Candidate)
            {
                Rectangle approve = new Rectangle(card.X + 14, card.Y + 118, 76, 24);
                Theme.DrawPillButton(g, approve, "采用", hover == (HApprove0 + index), true);
                hits[HApprove0 + index] = approve;
                DrawText(g, "仅确认后显示电量", Theme.FTiny, Theme.TextFaint,
                    new Rectangle(approve.Right + 8, card.Y + 118, card.Width - 112, 24),
                    Ellipsis(StringAlignment.Near, StringAlignment.Center));
            }

            using (Pen line = new Pen(Theme.Divider, 1f))
                g.DrawLine(line, card.X + 14, card.Y + 126, card.Right - 14, card.Y + 126);

            string left = d.Candidate ? "被动监听 · 候选" : (d.Transport + " · " + d.Protocol);
            DrawText(g, left, Theme.FTiny, Theme.TextFaint,
                new Rectangle(card.X + 14, card.Y + 134, card.Width - 62, 18),
                Ellipsis(StringAlignment.Near, StringAlignment.Center));
            // Per-device timestamp: the moment that device last reported. The
            // global refresh time is only a fallback for devices with no report.
            DateTime stamp = d.LastActivityUtc == DateTime.MinValue
                ? updated : d.LastActivityUtc.ToLocalTime();
            DrawText(g, stamp.ToString("HH:mm"), Theme.FTiny, Theme.TextFaint,
                new Rectangle(card.Right - 50, card.Y + 134, 36, 18),
                Ellipsis(StringAlignment.Far, StringAlignment.Center));
        }

        private void DrawSettings(Graphics g, Rectangle s)
        {
            Theme.FillRounded(g, s, 12, Color.White);
            Theme.OutlineRounded(g, s, 12, Theme.CardBorder, 1f);
            DrawText(g, "设置", Theme.FSection, Theme.TextMain, new Point(s.X + 14, s.Y + 9));
            DrawText(g, "点击齿轮可收起", Theme.FTiny, Theme.TextFaint,
                new Rectangle(s.Right - 110, s.Y + 9, 96, 20),
                Ellipsis(StringAlignment.Far, StringAlignment.Center));

            int row1 = s.Y + 38;
            DrawText(g, "显示位置", Theme.FSetting, Theme.TextMain,
                new Rectangle(s.X + 14, row1, 160, 26), Ellipsis(StringAlignment.Near, StringAlignment.Center));
            Rectangle ddPos = new Rectangle(s.Right - 14 - 180, row1, 180, 26);
            Theme.DrawDropdown(g, ddPos, PositionLabel(), hover == HPosition, true);
            hits[HPosition] = ddPos;

            int row2 = s.Y + 72;
            DrawText(g, "刷新频率 / 低电量变色", Theme.FSetting, Theme.TextMain,
                new Rectangle(s.X + 14, row2, 230, 26), Ellipsis(StringAlignment.Near, StringAlignment.Center));
            Rectangle ddThreshold = new Rectangle(s.Right - 14 - 66, row2, 66, 26);
            Rectangle ddInterval = new Rectangle(ddThreshold.X - 8 - 88, row2, 88, 26);
            Theme.DrawDropdown(g, ddInterval, IntervalLabel(), hover == HInterval, true);
            Theme.DrawDropdown(g, ddThreshold, settings.Threshold + "%", hover == HThreshold, true);
            hits[HInterval] = ddInterval;
            hits[HThreshold] = ddThreshold;

            int row3 = s.Y + 106;
            DrawText(g, "启动", Theme.FSetting, Theme.TextMain,
                new Rectangle(s.X + 14, row3, 160, 26), Ellipsis(StringAlignment.Near, StringAlignment.Center));
            Rectangle checkR = new Rectangle(s.Right - 14 - 180, row3, 180, 26);
            Theme.DrawCheckbox(g, checkR, settings.AutoStart);
            DrawText(g, "登录 Windows 时自动启动", Theme.FSetting, Theme.TextMain,
                new Rectangle(checkR.X + 21, row3, 159, 26), Ellipsis(StringAlignment.Near, StringAlignment.Center));
            hits[HAutoStart] = checkR;

            int row4 = s.Y + 140;
            DrawText(g, "已隐藏设备 (" + hiddenList.Count + ")", Theme.FSetting, Theme.TextMain,
                new Rectangle(s.X + 14, row4, 190, 26), Ellipsis(StringAlignment.Near, StringAlignment.Center));
            Rectangle toggle = new Rectangle(s.Right - 14 - 76, row4, 76, 26);
            Theme.DrawPillButton(g, toggle, settings.ShowHiddenList ? "收起" : "展开",
                hover == HHiddenToggle, settings.ShowHiddenList);
            hits[HHiddenToggle] = toggle;

            if (settings.ShowHiddenList)
            {
                int ry = s.Y + 172;
                for (int i = 0; i < hiddenList.Count && i < 24; i++)
                {
                    DrawText(g, hiddenList[i].Name, Theme.FSmall, Theme.TextSub,
                        new Rectangle(s.X + 14, ry, s.Width - 110, 24),
                        Ellipsis(StringAlignment.Near, StringAlignment.Center));
                    Rectangle restore = new Rectangle(s.Right - 14 - 76, ry + 1, 76, 23);
                    Theme.DrawPillButton(g, restore, "取消隐藏", hover == (HUnhideBase + i), false);
                    hits[HUnhideBase + i] = restore;
                    ry += HiddenRowH;
                }
            }
        }

        private string PositionLabel()
        {
            if (settings.DisplayPosition == 1) return "记住上次位置";
            if (settings.DisplayPosition == 2) return "屏幕中央";
            return "任务栏同排（优先）";
        }

        private string IntervalLabel()
        {
            if (settings.IntervalSec < 60) return "每 " + settings.IntervalSec + " 秒";
            if (settings.IntervalSec < 3600) return "每 " + (settings.IntervalSec / 60) + " 分钟";
            return "每 10 分钟";
        }

        private void DrawFooter(Graphics g, int y)
        {
            string left = settings.AutoRefresh ? ("每 " + LabelInterval() + "自动刷新") : "自动刷新已关闭";
            DrawText(g, left, Theme.FSmall, Theme.TextSub,
                new Rectangle(PadX, y, 150, FooterH), Ellipsis(StringAlignment.Near, StringAlignment.Center));

            int pages = PageCount();
            if (pages > 1)
            {
                Rectangle prev = new Rectangle(PadX + 158, y + 4, 22, 22);
                Rectangle next = new Rectangle(prev.Right + 5, y + 4, 22, 22);
                Theme.DrawArrow(g, prev, true, page > 0);
                Theme.DrawArrow(g, next, false, page < pages - 1);
                hits[HPrev] = prev;
                hits[HNext] = next;
                DrawText(g, (page + 1) + "/" + pages, Theme.FSmall, Theme.TextSub,
                    new Rectangle(next.Right + 6, y, 40, FooterH),
                    Ellipsis(StringAlignment.Near, StringAlignment.Center));
            }
            DrawText(g, "上次刷新 " + updated.ToString("HH:mm"), Theme.FSmall, Theme.TextSub,
                new Rectangle(PanelW - PadX - 140, y, 140, FooterH),
                Ellipsis(StringAlignment.Far, StringAlignment.Center));
        }

        private string LabelInterval()
        {
            if (settings.IntervalSec < 60) return settings.IntervalSec + " 秒";
            return (settings.IntervalSec / 60) + " 分钟";
        }

        private int HitTest(Point p)
        {
            Point logical = new Point((int)(p.X / scale), (int)(p.Y / scale));
            for (int i = 0; i < hits.Length; i++)
                if (!hits[i].IsEmpty && hits[i].Contains(logical)) return i;
            return -1;
        }

        private PowerDevice CardAt(Point p)
        {
            int lx = (int)(p.X / scale);
            int ly = (int)(p.Y / scale);
            int y = TopPad + HeaderH + 10;
            int full = PanelW - PadX * 2;
            int cardW = (full - CardGap) / 2;
            List<PowerDevice> list = PageDevices();
            for (int i = 0; i < list.Count; i++)
            {
                Rectangle card = list.Count == 1
                    ? new Rectangle(PadX, y, full, CardH)
                    : new Rectangle(PadX + i * (cardW + CardGap), y, cardW, CardH);
                if (card.Contains(lx, ly)) return list[i];
            }
            return null;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            // Only the title row and the strip above it may start a drag.
            int logicalY = (int)(e.Y / scale);
            bool inTitleZone = logicalY <= TopPad + HeaderH;
            if (e.Button == MouseButtons.Left && inTitleZone && HitTest(e.Location) == -1)
            {
                dragging = true;
                dragMoved = false;
                dragStart = Cursor.Position;
                dragOrigin = Location;
                Capture = true;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging)
            {
                Point cur = Cursor.Position;
                if (Math.Abs(cur.X - dragStart.X) > 2 || Math.Abs(cur.Y - dragStart.Y) > 2) dragMoved = true;
                // Keep the WHOLE window on the virtual desktop; the old clamp left
                // most of the panel off-screen and could be reached by accident.
                Rectangle virt = SystemInformation.VirtualScreen;
                int nx = dragOrigin.X + cur.X - dragStart.X;
                int ny = dragOrigin.Y + cur.Y - dragStart.Y;
                nx = Math.Max(virt.Left, Math.Min(virt.Right - Width, nx));
                ny = Math.Max(virt.Top, Math.Min(virt.Bottom - Height, ny));
                Location = new Point(nx, ny);
            }
            else
            {
                int logicalY = (int)(e.Y / scale);
                bool canDrag = logicalY <= TopPad + HeaderH;
                int h = HitTest(e.Location);
                Cursor = h != -1 ? Cursors.Hand : (canDrag ? Cursors.SizeAll : Cursors.Default);
                if (h != hover) { hover = h; Invalidate(); }
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging)
            {
                dragging = false;
                Capture = false;
                // A press-and-release on the title row that never moved the window
                // used to persist (0,0) and switch the mode to "remember position",
                // so the next open jumped to the top-left corner. Only a real move
                // may write the location down.
                if (dragMoved)
                {
                    lastDragEnd = DateTime.Now;
                    // The drag itself only keeps the window on the virtual desktop,
                    // which includes the strip covered by the taskbar. Re-fitting on
                    // release keeps what the user sees identical to what is stored,
                    // so the panel no longer shifts on the next open.
                    Location = FitOnScreen(Location);
                    settings.PanelX = Left;
                    settings.PanelY = Top;
                    settings.DisplayPosition = 1;
                    settings.Save();
                }
                Invalidate();
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (hover != -1) { hover = -1; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                PowerDevice target = CardAt(e.Location);
                if (target != null && CardMenuRequested != null)
                {
                    SuppressAutoHide = true;
                    CardMenuRequested(target, PointToScreen(e.Location));
                }
                base.OnMouseClick(e);
                return;
            }
            if (e.Button != MouseButtons.Left || DateTime.Now < ignoreClicksUntil ||
                DateTime.Now < lastDragEnd.AddMilliseconds(300))
            {
                base.OnMouseClick(e);
                return;
            }
            int h = HitTest(e.Location);
            switch (h)
            {
                case HRefresh:
                    if (RefreshRequested != null) RefreshRequested();
                    break;
                case HClose:
                    Hide();
                    break;
                case HGear:
                    settings.ShowSettings = !settings.ShowSettings;
                    settings.Save();
                    UpdateShape(true);
                    Invalidate();
                    break;
                case HAutoStart:
                    settings.AutoStart = !settings.AutoStart;
                    if (SettingsChanged != null) SettingsChanged();
                    Invalidate();
                    break;
                case HPosition:
                    ShowDropdown(hits[h], new string[] { "任务栏同排（优先）", "记住上次位置", "屏幕中央" },
                        settings.DisplayPosition, delegate(int idx)
                        {
                            settings.DisplayPosition = idx;
                            if (idx != 1) { settings.PanelX = -1; settings.PanelY = -1; }
                            settings.Save();
                            Location = ComputeLocation();
                            Invalidate();
                        });
                    break;
                case HInterval:
                    int[] gaps = new int[] { 30, 60, 180, 300 };
                    ShowDropdown(hits[h], new string[] { "每 30 秒", "每 1 分钟", "每 3 分钟", "每 5 分钟" },
                        IndexOf(gaps, settings.IntervalSec), delegate(int idx)
                        {
                            settings.IntervalSec = gaps[idx];
                            if (SettingsChanged != null) SettingsChanged();
                            Invalidate();
                        });
                    break;
                case HThreshold:
                    int[] steps = new int[] { 10, 15, 20, 25, 30 };
                    ShowDropdown(hits[h], new string[] { "10%", "15%", "20%", "25%", "30%" },
                        IndexOf(steps, settings.Threshold), delegate(int idx)
                        {
                            settings.Threshold = steps[idx];
                            if (SettingsChanged != null) SettingsChanged();
                            Invalidate();
                        });
                    break;
                case HPrev:
                    if (page > 0) { page--; Invalidate(); }
                    break;
                case HNext:
                    if (page < PageCount() - 1) { page++; Invalidate(); }
                    break;
                case HHiddenToggle:
                    settings.ShowHiddenList = !settings.ShowHiddenList;
                    settings.Save();
                    UpdateShape(true);
                    Invalidate();
                    break;
                case HApprove0:
                case HApprove1:
                    List<PowerDevice> list = PageDevices();
                    int idx2 = h - HApprove0;
                    if (idx2 < list.Count && !string.IsNullOrEmpty(list[idx2].PassiveKey))
                    {
                        if (ApproveRequested != null) ApproveRequested(list[idx2].PassiveKey);
                        ShowStatus("已采用该设备的自发帧，后续直接显示电量");
                    }
                    break;
                default:
                    if (h >= HUnhideBase && h < HUnhideBase + 24)
                    {
                        int idx = h - HUnhideBase;
                        if (idx < hiddenList.Count)
                        {
                            HiddenDevices.Unhide(hiddenList[idx].Id);
                            hiddenList = HiddenDevices.GetAll();
                            if (RefreshRequested != null) RefreshRequested();
                            UpdateShape(true);
                            Invalidate();
                        }
                    }
                    break;
            }
            base.OnMouseClick(e);
        }

        private static int IndexOf(int[] values, int current)
        {
            for (int i = 0; i < values.Length; i++) if (values[i] == current) return i;
            return 0;
        }

        private void ShowDropdown(Rectangle r, string[] options, int current, Action<int> onPick)
        {
            ContextMenuStrip cm = new ContextMenuStrip();
            cm.ShowImageMargin = false;
            cm.ShowCheckMargin = true;
            cm.BackColor = Color.White;
            cm.Font = Theme.FSetting;
            cm.RenderMode = ToolStripRenderMode.System;
            for (int i = 0; i < options.Length; i++)
            {
                int idx = i;
                ToolStripMenuItem item = new ToolStripMenuItem(options[i]);
                item.Checked = (i == current);
                item.Click += delegate(object s, EventArgs ev)
                {
                    // Never Dispose the menu from inside its own Click handler:
                    // the ToolStrip/oleacc (MSAA) query is still walking the items,
                    // and releasing it here is a use-after-free that crashes the
                    // CLR with 0xc0000005. Close now, dispose on the next UI tick.
                    onPick(idx);
                    cm.Close();
                    BeginInvoke(new Action(delegate { cm.Dispose(); }));
                };
                cm.Items.Add(item);
            }
            // Opening the menu deactivates the panel; without this the panel
            // hid itself after 4 seconds and left the menu floating.
            SuppressAutoHide = true;
            cm.Closed += delegate { SuppressAutoHide = false; };
            ignoreDeactivateUntil = DateTime.Now.AddSeconds(4);
            cm.Show(this, new Point((int)(r.X * scale), (int)(r.Bottom * scale)));
        }
    }
}
