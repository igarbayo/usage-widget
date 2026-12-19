// T3UsageTray: icono en la bandeja de Windows con el uso de las cuentas conectadas a T3 Code.
// Lee los datos del servidor local de T3 Code (server.getConfig -> providers[].usageLimits)
// con un token de solo lectura (scope orchestration:read). Solo funciona con T3 Code abierto.
// Compilar: build.cmd (usa el csc.exe que trae .NET Framework 4.x).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace T3UsageTray
{
    class UsageWindow
    {
        public string Id, Kind, Label;
        public double UsedPercent;
        public DateTime? ResetsAt;
    }

    class Account
    {
        public string Id, Name;
        public List<UsageWindow> Windows = new List<UsageWindow>();
        public bool NeedsAccess;
        public double MaxPercent
        {
            get { double m = 0; foreach (var w in Windows) if (w.UsedPercent > m) m = w.UsedPercent; return m; }
        }
    }

    class Snapshot
    {
        public List<Account> Accounts = new List<Account>();
        public string Error;      // null si todo fue bien
        public bool T3Closed;
        public DateTime TakenAt = DateTime.Now;
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (var mutex = new Mutex(true, "T3UsageTray.SingleInstance", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayContext());
            }
        }
    }

    static class T3Client
    {
        static readonly string T3Home = Environment.GetEnvironmentVariable("T3CODE_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3");
        static readonly string AppDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "T3UsageTray");
        static readonly string TokenFile = Path.Combine(AppDir, "token.txt");

        class UnauthorizedException : Exception { }

        public static Snapshot Fetch()
        {
            var snap = new Snapshot();
            string origin = ReadOrigin();
            if (origin == null) { snap.T3Closed = true; return snap; }
            try
            {
                string token = LoadToken(false);
                string json;
                try { json = GetConfig(origin, token); }
                catch (UnauthorizedException)
                {
                    token = LoadToken(true);
                    json = GetConfig(origin, token);
                }
                Parse(json, snap);
            }
            catch (WebException ex)
            {
                if (ex.Status == WebExceptionStatus.ConnectFailure) snap.T3Closed = true;
                else snap.Error = ex.Message;
            }
            catch (Exception ex) { snap.Error = ex.Message; }
            return snap;
        }

        static string ReadOrigin()
        {
            string f = Path.Combine(T3Home, "userdata", "server-runtime.json");
            if (!File.Exists(f)) return null;
            try
            {
                var d = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(f));
                object pid;
                if (d.TryGetValue("pid", out pid))
                {
                    try { Process.GetProcessById(Convert.ToInt32(pid)); }
                    catch (ArgumentException) { return null; } // proceso ya no existe: T3 Code cerrado
                }
                object o;
                return d.TryGetValue("origin", out o) ? (string)o : null;
            }
            catch { return null; }
        }

        static string LoadToken(bool forceNew)
        {
            if (!forceNew && File.Exists(TokenFile))
            {
                string t = File.ReadAllText(TokenFile).Trim();
                if (t.Length > 0) return t;
            }
            string cli = Path.Combine(T3Home, "bin", "t3.cmd");
            if (!File.Exists(cli)) throw new Exception("No encuentro t3.cmd en " + cli);
            var psi = new ProcessStartInfo("cmd.exe",
                "/c \"\"" + cli + "\" auth session issue --scope orchestration:read --ttl 365d --label \"Bandeja de uso\" --token-only\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd();
                p.StandardError.ReadToEnd();
                p.WaitForExit(60000);
                string token = output.Trim();
                if (p.ExitCode != 0 || token.Length == 0 || token.Contains(" "))
                    throw new Exception("No he podido crear el token de lectura de T3 Code");
                Directory.CreateDirectory(AppDir);
                File.WriteAllText(TokenFile, token);
                return token;
            }
        }

        static string GetConfig(string origin, string token)
        {
            // 1) ticket de un solo uso para abrir el WebSocket
            var req = (HttpWebRequest)WebRequest.Create(origin + "/api/auth/websocket-ticket/rpc");
            req.Method = "POST";
            req.Headers["Authorization"] = "Bearer " + token;
            req.ContentLength = 0;
            req.Timeout = 10000;
            string ticket;
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream()))
                {
                    var d = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(sr.ReadToEnd());
                    ticket = (string)d["ticket"];
                }
            }
            catch (WebException ex)
            {
                var r = ex.Response as HttpWebResponse;
                if (r != null && (r.StatusCode == HttpStatusCode.Unauthorized || r.StatusCode == HttpStatusCode.Forbidden))
                    throw new UnauthorizedException();
                throw;
            }

            // 2) WebSocket RPC: server.getConfig
            string wsUrl = origin.Replace("http://", "ws://").Replace("https://", "wss://") +
                "/ws?wsTicket=" + Uri.EscapeDataString(ticket) + "&orchestrationProtocol=2";
            using (var ws = new ClientWebSocket())
            using (var cts = new CancellationTokenSource(20000))
            {
                ws.ConnectAsync(new Uri(wsUrl), cts.Token).Wait();
                string msg = "{\"_tag\":\"Request\",\"id\":\"1\",\"tag\":\"server.getConfig\",\"payload\":{},\"headers\":[]}";
                ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(msg)), WebSocketMessageType.Text, true, cts.Token).Wait();
                var buf = new byte[65536];
                while (true)
                {
                    var ms = new MemoryStream();
                    WebSocketReceiveResult res;
                    do
                    {
                        res = ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token).Result;
                        if (res.MessageType == WebSocketMessageType.Close)
                            throw new Exception("T3 Code cerró la conexión");
                        ms.Write(buf, 0, res.Count);
                    } while (!res.EndOfMessage);
                    string text = Encoding.UTF8.GetString(ms.ToArray());
                    if (text.Contains("\"requestId\":\"1\"") && text.StartsWith("{\"_tag\":\"Exit\""))
                    {
                        try { ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(2000); } catch { }
                        return text;
                    }
                }
            }
        }

        static void Parse(string json, Snapshot snap)
        {
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            ser.RecursionLimit = 1000;
            var root = (Dictionary<string, object>)ser.DeserializeObject(json);
            var exit = (Dictionary<string, object>)root["exit"];
            if ((string)exit["_tag"] != "Success") throw new Exception("T3 Code devolvió un error");
            var value = (Dictionary<string, object>)exit["value"];
            foreach (object po in (object[])value["providers"])
            {
                var p = (Dictionary<string, object>)po;
                object en;
                if (p.TryGetValue("enabled", out en) && en is bool && !(bool)en) continue;
                object ulo;
                if (!p.TryGetValue("usageLimits", out ulo) || ulo == null) continue;
                var ul = (Dictionary<string, object>)ulo;
                var acc = new Account();
                acc.Id = Str(p, "instanceId");
                acc.Name = Str(p, "displayName") ?? acc.Id;
                object na;
                acc.NeedsAccess = ul.TryGetValue("needsUsageAccess", out na) && na is bool && (bool)na;
                object wo;
                if (ul.TryGetValue("windows", out wo) && wo is object[])
                {
                    foreach (object x in (object[])wo)
                    {
                        var w = (Dictionary<string, object>)x;
                        var uw = new UsageWindow();
                        uw.Id = Str(w, "id"); uw.Kind = Str(w, "kind"); uw.Label = Str(w, "label");
                        object up;
                        uw.UsedPercent = w.TryGetValue("usedPercent", out up) && up != null ? Convert.ToDouble(up, CultureInfo.InvariantCulture) : 0;
                        string ra = Str(w, "resetsAt");
                        DateTime dt;
                        if (ra != null && DateTime.TryParse(ra, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                            uw.ResetsAt = DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToLocalTime();
                        acc.Windows.Add(uw);
                    }
                }
                if (acc.Windows.Count == 0 && !acc.NeedsAccess) continue;
                snap.Accounts.Add(acc);
            }
        }

        static string Str(Dictionary<string, object> d, string k)
        {
            object o;
            return d.TryGetValue(k, out o) && o != null ? o.ToString() : null;
        }
    }

    static class Fmt
    {
        public static string WindowLabel(UsageWindow w)
        {
            if (w.Kind == "session") return "Sesión (5 h)";
            if (w.Kind == "weekly")
            {
                if (w.Label != null && w.Label != "Weekly")
                    return w.Label.Replace("· Weekly", "· semana").Replace("Weekly", "Semana");
                return "Semana";
            }
            return w.Label ?? w.Id;
        }

        public static string Short(UsageWindow w)
        {
            if (w.Kind == "session") return "ses.";
            if (w.Kind == "weekly") return "sem.";
            return w.Label ?? w.Id;
        }

        public static string Resets(DateTime? at)
        {
            if (at == null) return "";
            TimeSpan d = at.Value - DateTime.Now;
            if (d.TotalSeconds <= 0) return "se reinicia ya";
            string when;
            if (d.TotalHours < 1) when = (int)Math.Ceiling(d.TotalMinutes) + " min";
            else if (d.TotalHours < 24) when = (int)d.TotalHours + " h " + d.Minutes.ToString("00") + " min";
            else when = at.Value.ToString("ddd d, HH:mm", new CultureInfo("es-ES"));
            return (d.TotalHours < 24 ? "se reinicia en " : "se reinicia el ") + when;
        }

        public static Color ForPercent(double p)
        {
            if (p >= 90) return Color.FromArgb(229, 72, 77);
            if (p >= 70) return Color.FromArgb(245, 166, 35);
            return Color.FromArgb(48, 164, 108);
        }
    }

    class TrayContext : ApplicationContext
    {
        const int PollMs = 60000;
        static readonly int[] Thresholds = { 80, 95 };
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "T3UsageTray";

        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly HashSet<string> notified = new HashSet<string>();
        readonly SynchronizationContext ui;
        Snapshot last;
        PopupForm popup;
        DateTime popupClosedAt = DateTime.MinValue;
        bool fetching;
        ToolStripMenuItem autostartItem;

        public TrayContext()
        {
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            var menu = new ContextMenuStrip();
            menu.Items.Add("Actualizar ahora", null, delegate { Refresh(); });
            autostartItem = new ToolStripMenuItem("Iniciar con Windows", null, delegate { ToggleAutostart(); });
            autostartItem.Checked = IsAutostart();
            menu.Items.Add(autostartItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Salir", null, delegate { ExitThread(); });
            tray.ContextMenuStrip = menu;
            tray.Icon = IconPainter.Make(null, false);
            SetTrayText("Uso de T3 Code: cargando…");
            tray.Visible = true;
            tray.MouseClick += OnTrayClick;

            timer.Interval = PollMs;
            timer.Tick += delegate { Refresh(); };
            timer.Start();
            Refresh();
        }

        void OnTrayClick(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            // El clic en el icono quita el foco al panel y lo cierra justo antes: no lo reabras.
            if ((DateTime.Now - popupClosedAt).TotalMilliseconds < 300) return;
            if (popup != null && !popup.IsDisposed) { popup.Close(); return; }
            popup = new PopupForm(last);
            popup.FormClosed += delegate { popupClosedAt = DateTime.Now; popup = null; };
            popup.ShowNearTray();
            Refresh();
        }

        void Refresh()
        {
            if (fetching) return;
            fetching = true;
            Task.Factory.StartNew(() => T3Client.Fetch()).ContinueWith(t =>
            {
                ui.Post(delegate
                {
                    fetching = false;
                    Apply(t.Result);
                }, null);
            });
        }

        void Apply(Snapshot s)
        {
            last = s;
            double max = 0;
            foreach (var a in s.Accounts) if (a.MaxPercent > max) max = a.MaxPercent;
            bool ok = !s.T3Closed && s.Error == null && s.Accounts.Count > 0;
            var old = tray.Icon;
            tray.Icon = IconPainter.Make(ok ? (double?)max : null, ok);
            if (old != null) { DestroyIcon(old.Handle); old.Dispose(); }
            SetTrayText(Tooltip(s));
            if (popup != null && !popup.IsDisposed) popup.SetSnapshot(s);
            if (ok) CheckThresholds(s);
        }

        // NotifyIcon.Text en .NET 4 rechaza más de 63 caracteres aunque Windows admite 127:
        // se escribe el campo interno y se refresca el icono; si falla, se recorta a 63.
        void SetTrayText(string t)
        {
            if (t.Length > 127) t = t.Substring(0, 126) + "…";
            try
            {
                var bf = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                var field = typeof(NotifyIcon).GetField("text", bf);
                var upd = typeof(NotifyIcon).GetMethod("UpdateIcon", bf);
                if (field == null || upd == null) throw new MissingMemberException();
                field.SetValue(tray, t);
                if (tray.Visible) upd.Invoke(tray, new object[] { true });
            }
            catch
            {
                try { tray.Text = t.Length > 63 ? t.Substring(0, 62) + "…" : t; } catch { }
            }
        }

        string Tooltip(Snapshot s)
        {
            string t;
            if (s.T3Closed) t = "Uso de T3 Code: abre T3 Code para verlo";
            else if (s.Error != null) t = "Uso de T3 Code: error (" + s.Error + ")";
            else if (s.Accounts.Count == 0) t = "Uso de T3 Code: ninguna cuenta con uso activado";
            else
            {
                var sb = new StringBuilder();
                foreach (var a in s.Accounts)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(a.Name).Append(": ");
                    if (a.NeedsAccess) { sb.Append("sin permiso"); continue; }
                    for (int i = 0; i < a.Windows.Count; i++)
                    {
                        if (i > 0) sb.Append(" · ");
                        var w = a.Windows[i];
                        sb.Append(Math.Round(w.UsedPercent)).Append("% ").Append(Fmt.Short(w));
                    }
                }
                t = sb.ToString();
            }
            return t.Length > 127 ? t.Substring(0, 126) + "…" : t;
        }

        void CheckThresholds(Snapshot s)
        {
            foreach (var a in s.Accounts)
                foreach (var w in a.Windows)
                    for (int i = Thresholds.Length - 1; i >= 0; i--)
                    {
                        int th = Thresholds[i];
                        if (w.UsedPercent < th) continue;
                        string key = a.Id + "|" + w.Id + "|" + (w.ResetsAt.HasValue ? w.ResetsAt.Value.ToString("o") : "") + "|" + th;
                        if (notified.Add(key))
                        {
                            // Marca también los umbrales menores para no avisar dos veces.
                            for (int j = 0; j < i; j++)
                                notified.Add(a.Id + "|" + w.Id + "|" + (w.ResetsAt.HasValue ? w.ResetsAt.Value.ToString("o") : "") + "|" + Thresholds[j]);
                            tray.ShowBalloonTip(8000, a.Name + ": " + Math.Round(w.UsedPercent) + "% usado",
                                Fmt.WindowLabel(w) + ", " + Fmt.Resets(w.ResetsAt) + ".",
                                th >= 95 ? ToolTipIcon.Warning : ToolTipIcon.Info);
                        }
                        break;
                    }
        }

        static bool IsAutostart()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        void ToggleAutostart()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (IsAutostart()) k.DeleteValue(RunName, false);
                else k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
            }
            autostartItem.Checked = IsAutostart();
        }

        protected override void ExitThreadCore()
        {
            timer.Stop();
            tray.Visible = false;
            tray.Dispose();
            base.ExitThreadCore();
        }

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    }

    static class IconPainter
    {
        public static Icon Make(double? percent, bool ok)
        {
            int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
            using (var bmp = new Bitmap(size, size))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                Color c = ok && percent.HasValue ? Fmt.ForPercent(percent.Value) : Color.FromArgb(120, 120, 120);
                float r = size * 0.22f;
                using (var path = RoundRect(new RectangleF(0, 0, size - 1, size - 1), r))
                using (var b = new SolidBrush(c))
                    g.FillPath(b, path);
                string text = ok && percent.HasValue ? Math.Min(99, Math.Round(percent.Value)).ToString() : "–";
                if (ok && percent.HasValue && percent.Value >= 100) text = "!";
                float fs = size * (text.Length >= 2 ? 0.56f : 0.68f);
                using (var f = new Font("Segoe UI", fs, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(text, f, Brushes.White, new RectangleF(-1, 0, size + 2, size), sf);
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        public static GraphicsPath RoundRect(RectangleF rc, float r)
        {
            var p = new GraphicsPath();
            float d = r * 2;
            p.AddArc(rc.X, rc.Y, d, d, 180, 90);
            p.AddArc(rc.Right - d, rc.Y, d, d, 270, 90);
            p.AddArc(rc.Right - d, rc.Bottom - d, d, d, 0, 90);
            p.AddArc(rc.X, rc.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    class PopupForm : Form
    {
        Snapshot snap;
        static readonly Color Bg = Color.FromArgb(32, 32, 32);
        static readonly Color Fg = Color.FromArgb(240, 240, 240);
        static readonly Color Muted = Color.FromArgb(160, 160, 160);
        static readonly Color Track = Color.FromArgb(62, 62, 62);
        float scale;

        public PopupForm(Snapshot s)
        {
            snap = s;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Bg;
            DoubleBuffered = true;
            using (var g = CreateGraphics()) scale = g.DpiX / 96f;
            Width = S(340);
            Height = MeasureHeight();
        }

        int S(float v) { return (int)Math.Round(v * scale); }

        int MeasureHeight()
        {
            int h = S(16) + S(28); // margen + título
            if (snap == null || snap.T3Closed || snap.Error != null || snap.Accounts.Count == 0) return h + S(40) + S(24);
            foreach (var a in snap.Accounts)
                h += S(26) + (a.NeedsAccess ? S(22) : a.Windows.Count * S(46)) + S(8);
            return h + S(24);
        }

        public void SetSnapshot(Snapshot s)
        {
            snap = s;
            int oldBottom = Bottom;
            Height = MeasureHeight();
            Top = oldBottom - Height;
            Invalidate();
        }

        public void ShowNearTray()
        {
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            Left = Math.Min(Math.Max(wa.Left + S(8), Cursor.Position.X - Width / 2), wa.Right - Width - S(8));
            Top = wa.Bottom - Height - S(8);
            Show();
            Activate();
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Close(); }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ClassStyle |= 0x20000; /* CS_DROPSHADOW */ return cp; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (var pen = new Pen(Color.FromArgb(70, 70, 70)))
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

            int x = S(16), y = S(14), w = Width - S(32);
            using (var title = new Font("Segoe UI Semibold", 11f))
            using (var bold = new Font("Segoe UI Semibold", 9.5f))
            using (var body = new Font("Segoe UI", 9f))
            using (var small = new Font("Segoe UI", 8f))
            using (var fg = new SolidBrush(Fg))
            using (var muted = new SolidBrush(Muted))
            {
                g.DrawString("Uso de las cuentas de T3 Code", title, fg, x, y);
                y += S(30);

                if (snap == null) { g.DrawString("Cargando…", body, muted, x, y); return; }
                if (snap.T3Closed) { g.DrawString("T3 Code está cerrado. Ábrelo para ver el uso.", body, muted, new RectangleF(x, y, w, S(40))); return; }
                if (snap.Error != null) { g.DrawString("Error: " + snap.Error, body, muted, new RectangleF(x, y, w, S(40))); return; }
                if (snap.Accounts.Count == 0) { g.DrawString("Ninguna cuenta tiene activada la lectura de uso.", body, muted, new RectangleF(x, y, w, S(40))); return; }

                foreach (var a in snap.Accounts)
                {
                    g.DrawString(a.Name, bold, fg, x, y);
                    y += S(26);
                    if (a.NeedsAccess)
                    {
                        g.DrawString("Activa la lectura de uso en los ajustes de T3 Code.", small, muted, x, y);
                        y += S(22);
                    }
                    foreach (var uw in a.Windows)
                    {
                        string pct = Math.Round(uw.UsedPercent) + " %";
                        g.DrawString(Fmt.WindowLabel(uw), body, fg, x, y);
                        var ps = g.MeasureString(pct, body);
                        g.DrawString(pct, body, fg, x + w - ps.Width, y);
                        int by = y + S(21);
                        int bh = S(6);
                        using (var tp = IconPainter.RoundRect(new RectangleF(x, by, w, bh), bh / 2f))
                        using (var tb = new SolidBrush(Track)) g.FillPath(tb, tp);
                        float fw = (float)(w * Math.Max(0, Math.Min(100, uw.UsedPercent)) / 100.0);
                        if (fw >= bh)
                            using (var fp = IconPainter.RoundRect(new RectangleF(x, by, fw, bh), bh / 2f))
                            using (var fb = new SolidBrush(Fmt.ForPercent(uw.UsedPercent))) g.FillPath(fb, fp);
                        g.DrawString(Fmt.Resets(uw.ResetsAt), small, muted, x, by + S(8));
                        y += S(46);
                    }
                    y += S(8);
                }
                g.DrawString("Actualizado a las " + snap.TakenAt.ToString("HH:mm"), small, muted, x, Height - S(22));
            }
        }
    }
}
