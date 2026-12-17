using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System.Windows.Forms;
using Node = System.Collections.Generic.Dictionary<string, object>;

internal static partial class CycleWindows
{
    // Follow the last-focused branch through nested splits, skipping minimized windows.
    private static Node OverviewWindow(Node node)
    {
        return FocusOrder(node).FirstOrDefault(w => !Equals(((Node)w["state"])["type"], "minimized"));
    }

    // Remember actual focus across split boundaries. A split's childFocusOrder
    // only records which branch was visited last.
    private static readonly List<string> recentWindows = new List<string>();

    private static void RememberWindow(Node[] monitors)
    {
        var windows = new List<Node>();
        foreach (var monitor in monitors) CollectWindows(monitor, windows, true);
        var focused = windows.FirstOrDefault(w => Equals(w["hasFocus"], true));
        var live = new HashSet<string>(windows.Select(w => (string)w["id"]));
        lock (recentWindows)
        {
            recentWindows.RemoveAll(id => !live.Contains(id));
            if (focused == null) return;
            var idFocused = (string)focused["id"];
            recentWindows.Remove(idFocused);
            recentWindows.Insert(0, idFocused);
        }
    }

    private static IEnumerable<Node> FocusOrder(Node node)
    {
        if (Equals(node["type"], "window")) return new[] { node };
        var order = (object[])node["childFocusOrder"];
        return ScratchpadChildren(node).OrderBy(child =>
        {
            int index = Array.IndexOf(order, child["id"]);
            return index < 0 ? int.MaxValue : index;
        }).SelectMany(FocusOrder);
    }

    private static Node[] PickerWindows(Node workspace)
    {
        lock (recentWindows)
            return FocusOrder(workspace).OrderBy(w =>
            {
                if (Equals(w["hasFocus"], true)) return -1;
                int index = recentWindows.IndexOf((string)w["id"]);
                return index < 0 ? int.MaxValue : index;
            }).ToArray();
    }

    private sealed partial class Overview : Form
    {
        private Node[] spaces;
        private Rectangle[] cards;
        private string[] labels;
        private readonly List<IntPtr> previews = new List<IntPtr>();
        private int gap, caption, numberedCount, freeSlot;

        public static Node[] Entries(Node monitor, Node[] monitors)
        {
            var numbered = NumberedWorkspaces(monitor);
            if (!IsOverlayMonitor(monitor)) return numbered.ToArray();
            var specials = monitors.SelectMany(ScratchpadChildren)
                .Where(w => IsSpecialWorkspace((string)w["name"]) && ScratchpadChildren(w).Any())
                .OrderBy(w => WorkspaceProtocol.SpecialWorkspaces.IndexOf((string)w["name"], StringComparison.Ordinal));
            return numbered.Concat(specials).ToArray();
        }
        private readonly Color accent, onAccent, edge, error;
        private int hoverClose = -1;
        private string pressedClose;
        public event Action<string> CloseRequested;
        private int selected;
        private Bitmap backdrop;
        private static string cacheKey;
        private static Task<Dictionary<Size, Bitmap>> backgrounds;

        // Only the UI thread accesses the cache. Build both crops off the hook thread
        // and keep the finished opaque bitmaps across overview instances.
        public static Task<Dictionary<Size, Bitmap>> PrepareBackgrounds(Color tint, Size required)
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Themes\TranscodedWallpaper");
            var sizes = Screen.AllScreens.Select(s => s.Bounds.Size).Concat(new[] { required })
                .Where(size => !size.IsEmpty).Distinct().OrderBy(size => size.Width).ThenBy(size => size.Height).ToArray();
            var key = File.GetLastWriteTimeUtc(path).Ticks + "|" + tint.ToArgb() + "|" + string.Join("|", sizes);
            if (backgrounds != null && cacheKey == key) return backgrounds;
            cacheKey = key;
            var old = backgrounds;
            if (old != null) old.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion)
                    foreach (var image in t.Result.Values) image.Dispose();
            }, TaskScheduler.FromCurrentSynchronizationContext());
            backgrounds = Task.Run(() =>
            {
                var result = new Dictionary<Size, Bitmap>();
                try
                {
                    using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var source = Image.FromStream(stream))
                    {
                        double scale = 48.0 / Math.Max(source.Width, source.Height);
                        using (var small = new Bitmap(Math.Max(4, (int)(source.Width * scale)),
                            Math.Max(4, (int)(source.Height * scale))))
                        {
                            using (var g = Graphics.FromImage(small))
                            {
                                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                g.DrawImage(source, new Rectangle(0, 0, small.Width, small.Height));
                            }
                            foreach (var size in sizes) result.Add(size, RenderBackground(small, size, tint));
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                catch (OutOfMemoryException) { } // GDI+ also reports invalid images this way.
                return result;
            });
            return backgrounds;
        }

        private static Bitmap RenderBackground(Bitmap image, Size size, Color tint)
        {
            var buffer = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(buffer))
            {
                var bounds = new Rectangle(System.Drawing.Point.Empty, size);
                float scale = Math.Max(size.Width / (image.Width - 2f), size.Height / (image.Height - 2f));
                float w = image.Width * scale, h = image.Height * scale;
                g.InterpolationMode = InterpolationMode.Bicubic;
                g.DrawImage(image, (size.Width - w) / 2, (size.Height - h) / 2, w, h);
                using (var wash = new LinearGradientBrush(bounds,
                    Color.FromArgb(85, tint), Color.FromArgb(165, tint), 90f))
                    g.FillRectangle(wash, bounds);
            }
            return buffer;
        }

        public static void WarmUp()
        {
            var palette = BarPalette();
            PrepareBackgrounds(ColorTranslator.FromHtml(palette.ContainsKey("background")
                ? (string)palette["background"] : "#11140f"), Size.Empty);
        }

        private async void SetBackdrop()
        {
            var pending = PrepareBackgrounds(BackColor, ClientSize);
            var images = await pending;
            if (IsDisposed || Disposing || pending != backgrounds) return;
            if (images.TryGetValue(ClientSize, out backdrop)) Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (backdrop == null) base.OnPaintBackground(e);
            else e.Graphics.DrawImageUnscaled(backdrop, 0, 0);
        }

        public event Action<string> Chosen;
        private bool switching;
        private System.Drawing.Point lastPointer;

        private readonly bool dragging;

        private readonly string workspaceId;

        private Node[] CardEntries(Node monitor, Node[] monitors)
        {
            if (workspaceId == null) return Entries(monitor, monitors);
            var workspace = ScratchpadChildren(monitor).FirstOrDefault(w =>
                Equals(w["id"], workspaceId) && Equals(w["hasFocus"], true));
            if (workspace == null) return null;
            return PickerWindows(workspace);
        }

        public Overview(Node monitor, Node[] monitors = null, bool dragging = false, string workspaceId = null)
        {
            this.dragging = dragging;
            this.workspaceId = workspaceId;
            Text = workspaceId == null ? WorkspaceProtocol.OverviewTitle : "GlazeWM Window Picker";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            DoubleBuffered = TopMost = true;
            var bounds = DisplayBounds(monitor);
            Bounds = Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
            var palette = BarPalette();
            Func<string, string, Color> color = (key, fallback) =>
                ColorTranslator.FromHtml(palette.ContainsKey(key) ? (string)palette[key] : fallback);
            BackColor = color("background", "#11140f");
            ForeColor = color("on_background", "#e1e4da");
            accent = color("primary", "#a4d396");
            onAccent = color("on_primary", "#10380c");
            error = color("error", "#ffb4ab");
            edge = color("surface_variant", "#43483f");
            Arrange(CardEntries(monitor, monitors ?? new[] { monitor }));
        }

        private void Arrange(Node[] latest)
        {
            hoverClose = -1;
            spaces = latest;
            selected = Math.Max(0, Array.FindIndex(spaces, w => Equals(w[workspaceId == null ? "isDisplayed" : "hasFocus"], true)));
            cards = new Rectangle[spaces.Length];
            labels = new string[spaces.Length];
            gap = Math.Max(12, Math.Min(Width, Height) / 45);
            caption = gap + 18;
            numberedCount = workspaceId != null ? spaces.Length : spaces.Count(w => IsLocal((string)w["name"]));
            freeSlot = workspaceId != null ? 0 : AutomaticSlots.Except(spaces.Take(numberedCount)
                .Select(w => int.Parse(((string)w["name"]).Substring(1)))).FirstOrDefault();
            int specialCount = spaces.Length - numberedCount;
            int columns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(numberedCount)));
            int rows = Math.Max(1, (numberedCount + columns - 1) / columns);
            int specialWidth = Math.Min((Width - 7 * gap) / 6, (int)(Width * .15));
            int specialHeight = specialWidth * Height / Width;
            int strip = specialCount == 0 ? 0 : specialHeight + 2 * caption + gap;
            int available = Height - strip;
            double scale = Math.Min(0.65, Math.Min(
                (Width - gap * (columns + 4)) / (double)(columns * Width),
                (available - gap * (rows + 5) - rows * caption) / (double)(rows * Height)));
            int width = (int)(Width * scale), height = (int)(Height * scale);
            int top = (available - rows * (height + caption + gap) + gap) / 2;
            for (int i = 0; i < numberedCount; i++)
            {
                int row = i / columns;
                int count = Math.Min(columns, numberedCount - row * columns);
                int left = (Width - count * (width + gap) + gap) / 2;
                cards[i] = new Rectangle(left + i % columns * (width + gap),
                    top + row * (height + caption + gap), width, height);
            }
            int start = (Width - specialCount * (specialWidth + gap) + gap) / 2;
            for (int i = 0; i < specialCount; i++)
                cards[numberedCount + i] = new Rectangle(start + i * (specialWidth + gap),
                    available + caption - gap, specialWidth, specialHeight);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            SetBackdrop();
            lastPointer = PointToClient(Cursor.Position);
            BindPreviews();
        }

        // DWM streams the pixels. Only rebuild the grid when its sources or geometry change.
        private static IEnumerable<object> LayoutValues(Node[] workspaces)
        {
            foreach (var space in workspaces)
            {
                yield return space["id"];
                yield return Equals(space["type"], "window") ? space["title"] : space["name"];
                var windows = new List<Node>();
                CollectWindows(space, windows, true);
                foreach (var window in windows)
                {
                    yield return window["handle"];
                    yield return ((Node)window["state"])["type"];
                    yield return window["x"];
                    yield return window["y"];
                    yield return window["width"];
                    yield return window["height"];
                }
            }
        }

        public async void WatchLayout(string side)
        {
            using (var stop = new CancellationTokenSource())
            using (var session = new CommandSession())
            {
                FormClosedEventHandler cancel = (sender, args) => stop.Cancel();
                FormClosed += cancel;
                try
                {
                    while (!switching)
                    {
                        await Task.Delay(350, stop.Token);
                        Node[] latest = null;
                        await Task.Run(() => session.Run(stop.Token, (socket, timeout) =>
                        {
                            var monitors = ScratchpadMonitors(socket, timeout);
                            var monitor = monitors.FirstOrDefault(m => Prefix(m) == side);
                            if (monitor != null) latest = CardEntries(monitor, monitors);
                        }));
                        if (stop.IsCancellationRequested || switching) return;
                        if (latest == null) { Close(); return; }
                        if (MouseButtons != MouseButtons.None || LayoutValues(spaces).SequenceEqual(LayoutValues(latest))) continue;
                        var previous = spaces.Length == 0 ? null : spaces[selected]["id"];
                        Arrange(latest);
                        int index = Array.FindIndex(spaces, w => Equals(w["id"], previous));
                        if (index >= 0) selected = index;
                        BindPreviews();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { if (!stop.IsCancellationRequested) LogScratchpadError(error); }
                finally { FormClosed -= cancel; }
            }
        }

        private void BindPreviews()
        {
            foreach (var thumbnail in previews) DwmUnregisterThumbnail(thumbnail);
            previews.Clear();
            for (int i = 0; i < spaces.Length; i++)
            {
                if (workspaceId != null)
                {
                    var window = spaces[i];
                    bool minimized = Equals(((Node)window["state"])["type"], "minimized");
                    labels[i] = window["processName"] + (minimized ? " (minimized)" : "") + "  ·  " + window["title"];
                    var body = cards[i];
                    body.Offset(0, caption);
                    AddPreview(PreviewBounds(window), window, body);
                    continue;
                }
                var windows = new List<Node>();
                CollectWindows(spaces[i], windows, true);
                var visible = windows.Where(w => !Equals(((Node)w["state"])["type"], "minimized")).ToArray();
                var apps = windows.Select(w => Convert.ToString(w["processName"])).Distinct();
                labels[i] =
                    (windows.Count == 0 ? "Empty" : string.Join("  ·  ", apps) +
                    (visible.Length == 0 ? " (minimized)" : ""));
                var area = PreviewBounds(spaces[i]);
                if (i >= numberedCount && visible.Length > 0)
                    area = visible.Select(PreviewBounds).Aggregate(Rectangle.Union);
                // DWM paints above GDI, so keep live pixels below the clickable header.
                var preview = cards[i];
                preview.Offset(0, caption);
                foreach (var window in visible.OrderBy(w => Equals(w["hasFocus"], true)))
                    AddPreview(area, window, preview);
            }
            Invalidate();
        }

        private static Rectangle PreviewBounds(Node node)
        {
            return new Rectangle(Convert.ToInt32(node["x"]), Convert.ToInt32(node["y"]),
                Math.Max(1, Convert.ToInt32(node["width"])), Math.Max(1, Convert.ToInt32(node["height"])));
        }

        private void AddPreview(Rectangle space, Node window, Rectangle card)
        {
            // Hidden workspaces can use different origins. Map each tile relative to its workspace.
            double scale = Math.Min((card.Width - 12.0) / space.Width,
                (card.Height - 12.0) / space.Height);
            int width = (int)(Convert.ToInt32(window["width"]) * scale);
            int height = (int)(Convert.ToInt32(window["height"]) * scale);
            int x = card.X + (int)((card.Width - space.Width * scale) / 2 +
                (Convert.ToInt32(window["x"]) - space.X) * scale);
            int y = card.Y + (int)((card.Height - space.Height * scale) / 2 +
                (Convert.ToInt32(window["y"]) - space.Y) * scale);
            var area = Rectangle.Intersect(new Rectangle(x, y, width, height), Rectangle.Inflate(card, -5, -5));
            if (area.Width <= 0 || area.Height <= 0) return;
            IntPtr thumbnail;
            if (DwmRegisterThumbnail(Handle, new IntPtr(Convert.ToInt64(window["handle"])), out thumbnail) != 0) return;
            var properties = new ThumbnailProperties {
                Flags = 1 | 8, Visible = 1,
                Destination = new Rect { Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom }
            };
            if (DwmUpdateThumbnailProperties(thumbnail, ref properties) == 0) previews.Add(thumbnail);
            else DwmUnregisterThumbnail(thumbnail);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            foreach (var thumbnail in previews) DwmUnregisterThumbnail(thumbnail);
            if (dragPreview != IntPtr.Zero) DwmUnregisterThumbnail(dragPreview);
            backdrop = null;
            base.OnFormClosed(e);
        }

        private static GraphicsPath Outline(Rectangle r, int d)
        {
            var path = new GraphicsPath();
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var font = new Font("JetBrainsMono NFM", Math.Max(14, caption * .39f), FontStyle.Regular, GraphicsUnit.Pixel))
            using (var ring = new Pen(accent, 3))
            using (var border = new Pen(edge, 2))
            using (var surface = new SolidBrush(Color.FromArgb(190, BackColor)))
            using (var highlight = new SolidBrush(accent))
            using (var shadow = new SolidBrush(Color.FromArgb(68, Color.Black)))
            {
                if (numberedCount < cards.Length)
                {
                    var first = cards[numberedCount];
                    var heading = new Rectangle(first.Left, first.Top - caption, Width - first.Left, caption);
                    TextRenderer.DrawText(g, "Special workspaces", font, heading, ForeColor,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
                if (cards.Length == 0)
                    TextRenderer.DrawText(g, workspaceId == null ? "No open numbered workspaces" : "No windows on this workspace", font, ClientRectangle, ForeColor,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                for (int i = 0; i < cards.Length; i++)
                {
                    var r = cards[i];
                    r.Height += caption;
                    using (var path = Outline(r, 20))
                    {
                        g.TranslateTransform(0, 4);
                        g.FillPath(shadow, path);
                        g.ResetTransform();
                        g.FillPath(surface, path);
                        g.DrawPath(selected == i ? ring : border, path);
                    }
                    if (workspaceId != null)
                    {
                        var body = cards[i];
                        body.Offset(0, caption);
                        TextRenderer.DrawText(g, (string)spaces[i]["processName"], font, body, ForeColor,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    }
                    int inset = caption / 6;
                    var badge = new Rectangle(r.Left + inset, r.Top + inset, caption, caption - 2 * inset);
                    using (var outline = Outline(badge, 9))
                    {
                        g.FillPath(selected == i ? highlight : surface, outline);
                        if (selected != i) g.DrawPath(border, outline);
                    }
                    var name = workspaceId != null ? (i + 1).ToString() : (string)spaces[i]["name"];
                    if (workspaceId == null && i < numberedCount) name = name.Substring(1);
                    TextRenderer.DrawText(g, name, font, badge,
                        selected == i ? onAccent : ForeColor, TextFormatFlags.HorizontalCenter |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    var close = CloseBounds(i);
                    DrawClose(g, close, hoverClose == i);
                    TextRenderer.DrawText(g, labels[i] ?? "", font,
                        new Rectangle(badge.Right + inset, r.Top, Math.Max(1, close.Left - badge.Right - inset), caption),
                        ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                        TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                }
            }
        }

        private Rectangle CloseBounds(int i)
        {
            return new Rectangle(cards[i].Right - caption, cards[i].Top, caption, caption);
        }

        private void DrawClose(Graphics g, Rectangle bounds, bool hot)
        {
            int inset = bounds.Width / 6;
            var circle = Rectangle.Inflate(bounds, -inset, -inset);
            using (var fill = new SolidBrush(hot ? error : edge))
            using (var stroke = new Pen(hot ? BackColor : ForeColor, Math.Max(1.6f, caption / 22f)))
            {
                g.FillEllipse(fill, circle);
                int x = bounds.Left + bounds.Width / 2, y = bounds.Top + bounds.Height / 2;
                int d = Math.Max(4, bounds.Width / 8);
                stroke.StartCap = stroke.EndCap = LineCap.Round;
                g.DrawLine(stroke, x - d, y - d, x + d, y + d);
                g.DrawLine(stroke, x - d, y + d, x + d, y - d);
            }
        }

        private int Hit(System.Drawing.Point p)
        {
            return Array.FindIndex(cards, r => new Rectangle(r.X, r.Y, r.Width, r.Height + caption).Contains(p));
        }

        private void InvalidateCard(int index)
        {
            var area = cards[index];
            area.Height += caption;
            Invalidate(Rectangle.Inflate(area, 4, 4));
        }

        // Keep native move capture with the source while the grid is visible.
        protected override bool ShowWithoutActivation { get { return dragging; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                if (dragging) parameters.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return parameters;
            } }

        private IntPtr dragPreview;
        private Size dragSize;

        private void ShowDraggedWindow(IntPtr source, System.Drawing.Point point)
        {
            if (dragPreview == IntPtr.Zero)
            {
                Rect bounds;
                if (!GetWindowRect(source, out bounds)) return;
                int width = Math.Max(1, bounds.Right - bounds.Left);
                int height = Math.Max(1, bounds.Bottom - bounds.Top);
                double scale = Math.Min(1, Math.Min(ClientSize.Width * .14 / width, ClientSize.Height * .16 / height));
                dragSize = new Size(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
                if (DwmRegisterThumbnail(Handle, source, out dragPreview) != 0) return;
            }
            int x = point.X + 16, y = point.Y + 16;
            if (x + dragSize.Width > ClientSize.Width) x = point.X - dragSize.Width - 16;
            if (y + dragSize.Height > ClientSize.Height) y = point.Y - dragSize.Height - 16;
            var properties = new ThumbnailProperties {
                Flags = 1 | 4 | 8, Visible = ClientRectangle.Contains(point) ? 1 : 0, Opacity = 220,
                Destination = new Rect { Left = x, Top = y, Right = x + dragSize.Width, Bottom = y + dragSize.Height }
            };
            DwmUpdateThumbnailProperties(dragPreview, ref properties);
        }

        protected override void WndProc(ref Message message)
        {
            if (workspaceId != null || message.Msg != WorkspaceProtocol.OverviewDragMessage)
            {
                base.WndProc(ref message);
                return;
            }
            if (switching || !Visible || cards == null) return;
            var point = PointToClient(Cursor.Position);
            if (message.WParam == IntPtr.Zero) ShowDraggedWindow(message.LParam, point);
            int hit = Hit(point);
            // Only empty space inside this display creates a workspace.
            int target = hit < 0 && ClientRectangle.Contains(point) ? freeSlot : 0;
            if (hit >= 0 && !CloseBounds(hit).Contains(point) && !Equals(spaces[hit]["isDisplayed"], true))
            {
                if (hit != selected) { InvalidateCard(selected); selected = hit; InvalidateCard(selected); }
                var name = (string)spaces[hit]["name"];
                target = hit < numberedCount ? int.Parse(name.Substring(1)) : (int)name[0];
            }
            if (message.WParam.ToInt32() == 1) message.Result = new IntPtr(target);
            if (message.WParam != IntPtr.Zero)
            {
                switching = true;
                BeginInvoke(new Action(Close));
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (switching || lastPointer == e.Location) return;
            lastPointer = e.Location;
            int hit = Hit(e.Location);
            int hot = hit >= 0 && CloseBounds(hit).Contains(e.Location) ? hit : -1;
            if (hot != hoverClose)
            {
                if (hoverClose >= 0) Invalidate(CloseBounds(hoverClose));
                hoverClose = hot;
                if (hot >= 0) Invalidate(CloseBounds(hot));
            }
            if (hit >= 0 && hit != selected) { InvalidateCard(selected); selected = hit; InvalidateCard(selected); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            int hit = Hit(e.Location);
            pressedClose = hit >= 0 && e.Button == MouseButtons.Left && CloseBounds(hit).Contains(e.Location)
                ? (string)spaces[hit]["id"] : null;
            base.OnMouseDown(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (switching) return;
            int hit = Hit(e.Location);
            if (hit < 0 || e.Button != MouseButtons.Left) { Close(); return; }
            if (CloseBounds(hit).Contains(e.Location))
            {
                // A drag or layout change must never close a different workspace.
                if (pressedClose != null && Equals(spaces[hit]["id"], pressedClose))
                {
                    switching = true;
                    CloseRequested(pressedClose);
                }
                return;
            }
            if (pressedClose == null) Choose(hit);
        }

        public void Advance(int steps)
        {
            if (switching || spaces.Length == 0) return;
            selected = (selected + steps) % spaces.Length;
            Invalidate();
        }

        public void AcceptSelection()
        {
            if (spaces.Length == 0) Close();
            else Choose(selected);
        }

        private void Choose(int index)
        {
            if (switching) return;
            selected = index;
            switching = true;
            Chosen((string)spaces[index]["id"]);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (Visible && !Disposing && !switching)
                BeginInvoke(new Action(() => { if (!switching && !ContainsFocus && !IsDisposed) Close(); }));
        }

        private int AdjacentRow(int direction)
        {
            var current = cards[selected];
            int center = current.Left + current.Width / 2;
            return Enumerable.Range(0, cards.Length)
                .Where(i => Math.Sign(cards[i].Top - current.Top) == direction)
                .OrderBy(i => Math.Abs(cards[i].Top - current.Top))
                .ThenBy(i => Math.Abs(cards[i].Left + cards[i].Width / 2 - center))
                .DefaultIfEmpty(selected).First();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (key == Keys.Escape) { Close(); return true; }
            if (cards.Length == 0) return base.ProcessCmdKey(ref msg, key);
            int previous = selected;
            switch (key)
            {
                case Keys.Enter: Choose(selected); return true;
                case Keys.Left: selected--; break;
                case Keys.Right: selected++; break;
                case Keys.Up: selected = AdjacentRow(-1); break;
                case Keys.Down: selected = AdjacentRow(1); break;
                default: return base.ProcessCmdKey(ref msg, key);
            }
            selected = Math.Max(0, Math.Min(cards.Length - 1, selected));
            InvalidateCard(previous);
            InvalidateCard(selected);
            return true;
        }
    }
}
