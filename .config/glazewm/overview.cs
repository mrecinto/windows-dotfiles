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
        if (Equals(node["type"], "window"))
            return Equals(((Node)node["state"])["type"], "minimized") ? null : node;

        var order = (object[])node["childFocusOrder"];
        foreach (var child in ScratchpadChildren(node).OrderBy(item =>
        {
            int index = Array.IndexOf(order, item["id"]);
            return index < 0 ? int.MaxValue : index;
        }))
        {
            var window = OverviewWindow(child);
            if (window != null) return window;
        }
        return null;
    }

    private sealed partial class Overview : Form
    {
        private Node[] spaces;
        private Rectangle[] cards;
        private string[] labels;
        private readonly List<IntPtr> previews = new List<IntPtr>();
        private int columns, gap, caption;
        private readonly Color accent, onAccent, edge;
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

        public Overview(Node monitor)
        {
            Text = "Workspace overview";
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
            edge = color("surface_variant", "#43483f");
            Arrange(NumberedWorkspaces(monitor).ToArray());
        }

        private void Arrange(Node[] latest)
        {
            spaces = latest;
            selected = Math.Max(0, Array.FindIndex(spaces, w => Equals(w["isDisplayed"], true)));
            cards = new Rectangle[spaces.Length];
            labels = new string[spaces.Length];
            gap = Math.Max(12, Math.Min(Width, Height) / 45);
            caption = gap + 18;
            columns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(spaces.Length)));
            int rows = Math.Max(1, (spaces.Length + columns - 1) / columns);
            double scale = Math.Min(0.65, Math.Min(
                (Width - gap * (columns + 4)) / (double)(columns * Width),
                (Height - gap * (rows + 5) - rows * caption) / (double)(rows * Height)));
            int width = (int)(Width * scale), height = (int)(Height * scale);
            int left = (Width - columns * (width + gap) + gap) / 2;
            int top = (Height - rows * (height + caption + gap) + gap) / 2;
            for (int i = 0; i < spaces.Length; i++)
            {
                int row = i / columns;
                int count = Math.Min(columns, spaces.Length - row * columns);
                int offset = (columns - count) * (width + gap) / 2;
                cards[i] = new Rectangle(left + offset + i % columns * (width + gap),
                    top + row * (height + caption + gap), width, height);
            }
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
                yield return space["name"];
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
                            var monitor = ScratchpadMonitors(socket, timeout).FirstOrDefault(m => Prefix(m) == side);
                            if (monitor != null) latest = NumberedWorkspaces(monitor).ToArray();
                        }));
                        if (stop.IsCancellationRequested || switching || latest == null) return;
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
                var windows = new List<Node>();
                CollectWindows(spaces[i], windows, true);
                var visible = windows.Where(w => !Equals(((Node)w["state"])["type"], "minimized")).ToArray();
                var apps = windows.Select(w => Convert.ToString(w["processName"])).Distinct();
                labels[i] =
                    (windows.Count == 0 ? "Empty" : string.Join("  ·  ", apps) +
                    (visible.Length == 0 ? " (minimized)" : ""));
                foreach (var window in visible.OrderBy(w => Equals(w["hasFocus"], true)))
                    AddPreview(spaces[i], window, cards[i]);
            }
            Invalidate();
        }

        private void AddPreview(Node space, Node window, Rectangle card)
        {
            // Hidden workspaces can use different origins. Map each tile relative to its workspace.
            double scale = Math.Min((card.Width - 12.0) / Convert.ToInt32(space["width"]),
                (card.Height - 12.0) / Convert.ToInt32(space["height"]));
            int width = (int)(Convert.ToInt32(window["width"]) * scale);
            int height = (int)(Convert.ToInt32(window["height"]) * scale);
            int x = card.X + (int)((card.Width - Convert.ToInt32(space["width"]) * scale) / 2 +
                (Convert.ToInt32(window["x"]) - Convert.ToInt32(space["x"])) * scale);
            int y = card.Y + (int)((card.Height - Convert.ToInt32(space["height"]) * scale) / 2 +
                (Convert.ToInt32(window["y"]) - Convert.ToInt32(space["y"])) * scale);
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
                if (cards.Length == 0)
                    TextRenderer.DrawText(g, "No open numbered workspaces", font, ClientRectangle, ForeColor,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                for (int i = 0; i < cards.Length; i++)
                {
                    var r = cards[i];
                    using (var path = Outline(r, 20))
                    {
                        g.TranslateTransform(0, 4);
                        g.FillPath(shadow, path);
                        g.ResetTransform();
                        g.FillPath(surface, path);
                        g.DrawPath(selected == i ? ring : border, path);
                    }
                    int inset = caption / 6;
                    var badge = new Rectangle(r.Left, r.Bottom + inset, caption, caption - 2 * inset);
                    using (var outline = Outline(badge, 9))
                    {
                        g.FillPath(selected == i ? highlight : surface, outline);
                        if (selected != i) g.DrawPath(border, outline);
                    }
                    TextRenderer.DrawText(g, ((string)spaces[i]["name"]).Substring(1), font, badge,
                        selected == i ? onAccent : ForeColor, TextFormatFlags.HorizontalCenter |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    TextRenderer.DrawText(g, labels[i] ?? "", font,
                        new Rectangle(badge.Right + inset, r.Bottom, r.Width - caption - inset, caption),
                        ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                        TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                }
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

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (switching || lastPointer == e.Location) return;
            lastPointer = e.Location;
            int hit = Hit(e.Location);
            if (hit >= 0 && hit != selected) { InvalidateCard(selected); selected = hit; InvalidateCard(selected); }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            int hit = Hit(e.Location);
            if (hit >= 0 && e.Button == MouseButtons.Left) Choose(hit);
            else Close();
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
                case Keys.Up: selected -= columns; break;
                case Keys.Down: selected += columns; break;
                default: return base.ProcessCmdKey(ref msg, key);
            }
            selected = Math.Max(0, Math.Min(cards.Length - 1, selected));
            InvalidateCard(previous);
            InvalidateCard(selected);
            return true;
        }
    }
}
