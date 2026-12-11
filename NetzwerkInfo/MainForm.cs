using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace NetzwerkInfo;

public sealed class MainForm : Form
{
    readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    readonly ListView lvOverview = MakeList();
    readonly ListView lvAdapters = MakeList();
    readonly ListView lvWifi = MakeList();
    readonly ListView lvHistory = MakeList("Zeitpunkt", "Ping", "Jitter", "Download", "Upload");
    readonly Label lblStatus = new()
    {
        Dock = DockStyle.Bottom, Height = 26, TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(8, 0, 0, 0), ForeColor = Color.DimGray,
    };

    readonly Label valPing = BigValue(), valJitter = BigValue(), valDown = BigValue(), valUp = BigValue();
    readonly Button btnSpeed = new() { Text = "Speedtest starten", AutoSize = true, Padding = new Padding(14, 4, 14, 4) };
    readonly ProgressBar progress = new() { Dock = DockStyle.Fill, Maximum = 100 };
    readonly Label lblSpeedStatus = new()
    {
        AutoSize = true, Margin = new Padding(12, 12, 0, 0),
        Text = $"Bereit. Server: {SpeedTest.Server}",
    };

    readonly System.Windows.Forms.Timer wifiTimer = new() { Interval = 3000 };
    TabPage? wifiPage;
    CancellationTokenSource? speedCts;
    bool refreshing;

    public MainForm()
    {
        Text = "NetzwerkInfo";
        Font = new Font("Segoe UI", 10f);
        Size = new Size(980, 700);
        MinimumSize = new Size(720, 480);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        var btnRefresh = new Button { Text = "Aktualisieren (F5)", AutoSize = true };
        btnRefresh.Click += async (_, _) => await RefreshAllAsync();
        var btnCopy = new Button { Text = "Tab als Text kopieren", AutoSize = true };
        btnCopy.Click += (_, _) => CopyCurrentTab();
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
        toolbar.Controls.Add(btnRefresh);
        toolbar.Controls.Add(btnCopy);

        tabs.TabPages.Add(MakeTab("Übersicht", lvOverview));
        tabs.TabPages.Add(MakeTab("Adapter", lvAdapters));
        tabs.TabPages.Add(wifiPage = MakeTab("WLAN", lvWifi));
        tabs.TabPages.Add(BuildSpeedTab());
        tabs.SelectedIndexChanged += (_, _) => wifiTimer.Enabled = tabs.SelectedTab == wifiPage;
        wifiTimer.Tick += async (_, _) => { if (!refreshing) await FillWifiAsync(); };

        // Reihenfolge wichtig für das Docking: Fill zuerst hinzufügen
        Controls.Add(tabs);
        Controls.Add(toolbar);
        Controls.Add(lblStatus);

        KeyDown += async (_, e) => { if (e.KeyCode == Keys.F5) await RefreshAllAsync(); };
        Shown += async (_, _) => await RefreshAllAsync();
        FormClosing += (_, _) => speedCts?.Cancel();
    }

    // ───────────────────────── UI-Bausteine ─────────────────────────

    static ListView MakeList(params string[] columns)
    {
        if (columns.Length == 0) columns = ["Eigenschaft", "Wert"];
        var lv = new ListView
        {
            View = View.Details, FullRowSelect = true, GridLines = false, Dock = DockStyle.Fill,
            HeaderStyle = ColumnHeaderStyle.Nonclickable, ShowItemToolTips = true,
        };
        foreach (var c in columns) lv.Columns.Add(c, 170);
        if (columns.Length == 2)
        {
            lv.Columns[0].Width = 260;
            lv.Resize += (_, _) =>
                lv.Columns[1].Width = Math.Max(200, lv.ClientSize.Width - lv.Columns[0].Width - 4);
        }
        // Strg+C kopiert markierte Zeilen
        lv.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.C && lv.SelectedItems.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (ListViewItem it in lv.SelectedItems)
                    sb.AppendLine(string.Join("\t", it.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(s => s.Text)));
                Clipboard.SetText(sb.ToString());
            }
        };
        return lv;
    }

    static TabPage MakeTab(string title, Control content)
    {
        var page = new TabPage(title) { Padding = new Padding(6) };
        page.Controls.Add(content);
        return page;
    }

    static Label BigValue() => new()
    {
        Text = "–", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
        Font = new Font("Segoe UI", 20f, FontStyle.Bold),
    };

    static Control Card(string caption, Label value)
    {
        var panel = new Panel { Dock = DockStyle.Fill, Margin = new Padding(5), BorderStyle = BorderStyle.FixedSingle };
        var cap = new Label
        {
            Text = caption, Dock = DockStyle.Top, Height = 28, ForeColor = Color.DimGray,
            TextAlign = ContentAlignment.MiddleCenter,
        };
        panel.Controls.Add(value);
        panel.Controls.Add(cap);
        return panel;
    }

    TabPage BuildSpeedTab()
    {
        var page = new TabPage("Speedtest") { Padding = new Padding(8) };
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var cards = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1 };
        for (int i = 0; i < 4; i++) cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        cards.Controls.Add(Card("Ping", valPing), 0, 0);
        cards.Controls.Add(Card("Jitter", valJitter), 1, 0);
        cards.Controls.Add(Card("Download", valDown), 2, 0);
        cards.Controls.Add(Card("Upload", valUp), 3, 0);

        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        row.Controls.Add(btnSpeed);
        row.Controls.Add(lblSpeedStatus);
        btnSpeed.Click += async (_, _) => await ToggleSpeedTestAsync();

        var histLabel = new Label { Text = "Verlauf (diese Sitzung)", AutoSize = true, Margin = new Padding(3, 12, 0, 4) };

        root.Controls.Add(cards, 0, 0);
        root.Controls.Add(row, 0, 1);
        root.Controls.Add(progress, 0, 2);
        root.Controls.Add(histLabel, 0, 3);
        root.Controls.Add(lvHistory, 0, 4);
        page.Controls.Add(root);
        return page;
    }

    static void FillList(ListView lv, IEnumerable<(string group, string key, string? value)> rows)
    {
        lv.BeginUpdate();
        lv.Items.Clear();
        lv.Groups.Clear();
        var groups = new Dictionary<string, ListViewGroup>();
        foreach (var (group, key, value) in rows)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (!groups.TryGetValue(group, out var g))
                lv.Groups.Add(g = groups[group] = new ListViewGroup(group));
            lv.Items.Add(new ListViewItem(new[] { key, value }, g) { ToolTipText = value });
        }
        lv.EndUpdate();
    }

    // ───────────────────────── Daten laden ─────────────────────────

    async Task RefreshAllAsync()
    {
        if (refreshing) return;
        refreshing = true;
        lblStatus.Text = "Lade Netzwerkdaten …";
        Cursor = Cursors.AppStarting;
        try
        {
            FillAdapters();
            await FillWifiAsync();
            await FillOverviewAsync();
            lblStatus.Text = $"Aktualisiert: {DateTime.Now:T}";
        }
        catch (Exception ex)
        {
            lblStatus.Text = "Fehler: " + ex.Message;
        }
        finally
        {
            refreshing = false;
            Cursor = Cursors.Default;
        }
    }

    static IEnumerable<NetworkInterface> Interfaces() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .OrderBy(n => n.OperationalStatus == OperationalStatus.Up ? 0 : 1)
            .ThenBy(n => n.Name);

    static IPAddress? Gateway4(NetworkInterface ni)
    {
        try
        {
            return ni.GetIPProperties().GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
        }
        catch { return null; }
    }

    async Task FillOverviewAsync()
    {
        var rows = new List<(string, string, string?)>();
        var gp = IPGlobalProperties.GetIPGlobalProperties();

        const string sys = "System";
        rows.Add((sys, "Computername", Environment.MachineName));
        rows.Add((sys, "Domäne", string.IsNullOrEmpty(gp.DomainName) ? "(keine / Arbeitsgruppe)" : gp.DomainName));
        rows.Add((sys, "Netzwerk verfügbar", NetworkInterface.GetIsNetworkAvailable() ? "Ja" : "Nein"));

        var active = Interfaces().FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up && Gateway4(n) != null);
        var gateway = active != null ? Gateway4(active) : null;
        const string con = "Aktive Verbindung";
        if (active != null)
        {
            var p = active.GetIPProperties();
            rows.Add((con, "Adapter", active.Name));
            rows.Add((con, "Gerät", active.Description));
            rows.Add((con, "Typ", TypeName(active.NetworkInterfaceType)));
            if (active.Speed > 0) rows.Add((con, "Verbindungsgeschwindigkeit", FormatBps(active.Speed)));
            foreach (var u in p.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork))
                rows.Add((con, "Lokale IPv4-Adresse", $"{u.Address}/{u.PrefixLength}"));
            foreach (var u in p.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetworkV6
                                                           && !u.Address.IsIPv6LinkLocal))
                rows.Add((con, "IPv6-Adresse", u.Address.ToString()));
            rows.Add((con, "Standardgateway", gateway?.ToString()));
            rows.Add((con, "DNS-Server", Join(p.DnsAddresses)));
            rows.Add((con, "MAC-Adresse", FormatMac(active.GetPhysicalAddress())));
        }
        else
        {
            rows.Add((con, "Status", "Keine Verbindung mit Standardgateway gefunden"));
        }

        // Internet-Infos und Pings parallel abfragen
        var traceTask = GetTraceAsync();
        var targets = new List<(string name, string host)>();
        if (gateway != null) targets.Add(($"Gateway ({gateway})", gateway.ToString()));
        targets.Add(("Cloudflare DNS (1.1.1.1)", "1.1.1.1"));
        targets.Add(("Google DNS (8.8.8.8)", "8.8.8.8"));
        var pingTasks = targets.Select(t => PingAsync(t.host)).ToArray();

        const string net = "Internet";
        var trace = await traceTask;
        if (trace.TryGetValue("ip", out var publicIp))
        {
            rows.Add((net, "Öffentliche IP-Adresse", publicIp));
            rows.Add((net, "Reverse-DNS (zeigt oft den Anbieter)", await ReverseDnsAsync(publicIp)));
            if (trace.TryGetValue("loc", out var loc)) rows.Add((net, "Land", CountryName(loc)));
            if (trace.TryGetValue("colo", out var colo)) rows.Add((net, "Nächstes Cloudflare-Rechenzentrum", colo));
            if (trace.TryGetValue("http", out var http)) rows.Add((net, "HTTP-Version", http));
        }
        else
        {
            rows.Add((net, "Öffentliche IP-Adresse", trace.GetValueOrDefault("error", "nicht ermittelbar")));
        }

        const string lat = "Latenz (4 Pings)";
        var pingResults = await Task.WhenAll(pingTasks);
        for (int i = 0; i < targets.Count; i++) rows.Add((lat, targets[i].name, pingResults[i]));

        FillList(lvOverview, rows);
    }

    void FillAdapters()
    {
        var rows = new List<(string, string, string?)>();
        foreach (var ni in Interfaces())
        {
            string g = $"{ni.Name}  –  {Status(ni.OperationalStatus)}";
            rows.Add((g, "Gerät", ni.Description));
            rows.Add((g, "Typ", TypeName(ni.NetworkInterfaceType)));
            rows.Add((g, "Status", Status(ni.OperationalStatus)));
            if (ni.Speed > 0) rows.Add((g, "Verbindungsgeschwindigkeit", FormatBps(ni.Speed)));
            rows.Add((g, "MAC-Adresse", FormatMac(ni.GetPhysicalAddress())));

            IPInterfaceProperties p;
            try { p = ni.GetIPProperties(); } catch { continue; }
            foreach (var u in p.UnicastAddresses)
            {
                if (u.Address.AddressFamily == AddressFamily.InterNetwork)
                    rows.Add((g, "IPv4-Adresse", $"{u.Address}/{u.PrefixLength}  (Maske {u.IPv4Mask})"));
                else
                    rows.Add((g, "IPv6-Adresse", $"{u.Address}" + (u.Address.IsIPv6LinkLocal ? "  (link-lokal)" : "")));
            }
            rows.Add((g, "Standardgateway", Join(p.GatewayAddresses.Select(a => a.Address))));
            rows.Add((g, "DNS-Server", Join(p.DnsAddresses)));
            rows.Add((g, "DNS-Suffix", p.DnsSuffix));
            try
            {
                var v4 = p.GetIPv4Properties();
                if (v4 != null)
                {
                    rows.Add((g, "DHCP aktiviert", v4.IsDhcpEnabled ? "Ja" : "Nein"));
                    rows.Add((g, "MTU", v4.Mtu.ToString()));
                }
            }
            catch { /* Adapter ohne IPv4 */ }
            rows.Add((g, "DHCP-Server", Join(p.DhcpServerAddresses)));
            try
            {
                var s = ni.GetIPStatistics();
                rows.Add((g, "Empfangen (seit Start)", FormatBytes(s.BytesReceived)));
                rows.Add((g, "Gesendet (seit Start)", FormatBytes(s.BytesSent)));
            }
            catch { }
        }
        FillList(lvAdapters, rows);
    }

    async Task FillWifiAsync()
    {
        var output = await RunAsync("netsh", "wlan show interfaces");
        var pairs = new List<(string group, string key, string value)>();
        string group = "WLAN";
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            int i = line.IndexOf(" : ", StringComparison.Ordinal);
            if (i < 0) continue;
            var key = line[..i].Trim();
            var value = line[(i + 3)..].Trim();
            if (key.Equals("Name", StringComparison.OrdinalIgnoreCase)) group = value;
            pairs.Add((group, key, value));
        }

        if (pairs.Count == 0)
        {
            var msg = string.Join(" ", output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
            pairs.Add(("WLAN", "Hinweis", msg.Length > 0 ? msg : "Keine WLAN-Informationen verfügbar."));
        }

        // Gleiche Struktur? Dann nur Werte aktualisieren (kein Flackern, Scrollposition bleibt)
        if (lvWifi.Items.Count == pairs.Count &&
            pairs.Select((p, i) => lvWifi.Items[i].Text == p.key).All(x => x))
        {
            for (int i = 0; i < pairs.Count; i++)
                if (lvWifi.Items[i].SubItems[1].Text != pairs[i].value)
                    lvWifi.Items[i].SubItems[1].Text = pairs[i].value;
            return;
        }
        FillList(lvWifi, pairs.Select(p => (p.group, p.key, (string?)p.value)));
    }

    // ───────────────────────── Speedtest ─────────────────────────

    async Task ToggleSpeedTestAsync()
    {
        if (speedCts != null) { speedCts.Cancel(); return; }

        speedCts = new CancellationTokenSource();
        var ct = speedCts.Token;
        btnSpeed.Text = "Abbrechen";
        valPing.Text = valJitter.Text = valDown.Text = valUp.Text = "–";
        progress.Value = 0;
        try
        {
            lblSpeedStatus.Text = "Messe Latenz …";
            var (ping, jitter) = await SpeedTest.MeasureLatencyAsync(ct);
            valPing.Text = $"{ping:0} ms";
            valJitter.Text = $"{jitter:0.0} ms";
            progress.Value = 8;

            lblSpeedStatus.Text = "Messe Download …";
            double down = await SpeedTest.MeasureThroughputAsync(true, 10, ct,
                r => valDown.Text = FormatMbps(r), p => progress.Value = 8 + (int)(p * 46));

            lblSpeedStatus.Text = "Messe Upload …";
            double up = await SpeedTest.MeasureThroughputAsync(false, 10, ct,
                r => valUp.Text = FormatMbps(r), p => progress.Value = 54 + (int)(p * 46));

            valDown.Text = FormatMbps(down);
            valUp.Text = FormatMbps(up);
            progress.Value = 100;
            lblSpeedStatus.Text = $"Fertig um {DateTime.Now:T}  ·  Server: {SpeedTest.Server}";
            lvHistory.Items.Insert(0, new ListViewItem(new[]
            {
                DateTime.Now.ToString("g"), $"{ping:0} ms", $"{jitter:0.0} ms", FormatMbps(down), FormatMbps(up),
            }));
        }
        catch (OperationCanceledException)
        {
            lblSpeedStatus.Text = "Abgebrochen.";
        }
        catch (Exception ex)
        {
            lblSpeedStatus.Text = "Fehler: " + ex.Message;
        }
        finally
        {
            speedCts.Dispose();
            speedCts = null;
            if (!IsDisposed) btnSpeed.Text = "Speedtest starten";
        }
    }

    // ───────────────────────── Hilfsfunktionen ─────────────────────────

    static async Task<Dictionary<string, string>> GetTraceAsync()
    {
        var result = new Dictionary<string, string>();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var text = await SpeedTest.Http.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", cts.Token);
            foreach (var line in text.Split('\n'))
            {
                int i = line.IndexOf('=');
                if (i > 0) result[line[..i].Trim()] = line[(i + 1)..].Trim();
            }
        }
        catch (Exception ex)
        {
            result["error"] = "nicht ermittelbar (" + ex.Message + ")";
        }
        return result;
    }

    static async Task<string> ReverseDnsAsync(string ip)
    {
        try
        {
            var task = Dns.GetHostEntryAsync(ip);
            if (await Task.WhenAny(task, Task.Delay(3000)) != task) return "(Zeitüberschreitung)";
            var host = (await task).HostName;
            return host == ip ? "(kein Eintrag)" : host;
        }
        catch { return "(kein Eintrag)"; }
    }

    static async Task<string> PingAsync(string host)
    {
        var times = new List<long>();
        int sent = 0;
        using var ping = new Ping();
        for (int i = 0; i < 4; i++)
        {
            sent++;
            try
            {
                var reply = await ping.SendPingAsync(host, 1000);
                if (reply.Status == IPStatus.Success) times.Add(reply.RoundtripTime);
            }
            catch { }
        }
        if (times.Count == 0) return "keine Antwort";
        int loss = (sent - times.Count) * 100 / sent;
        return $"Ø {times.Average():0} ms  (min {times.Min()} / max {times.Max()} ms)" +
               (loss > 0 ? $",  {loss} % Verlust" : "");
    }

    static readonly Encoding OemEncoding = GetOemEncoding();

    static Encoding GetOemEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch { return Encoding.UTF8; }
    }

    static async Task<string> RunAsync(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = OemEncoding,
            };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            return output;
        }
        catch (Exception ex) { return ex.Message; }
    }

    void CopyCurrentTab()
    {
        ListView? lv = tabs.SelectedTab?.Text switch
        {
            "Übersicht" => lvOverview,
            "Adapter" => lvAdapters,
            "WLAN" => lvWifi,
            _ => lvHistory,
        };
        var sb = new StringBuilder();
        sb.AppendLine($"NetzwerkInfo – {tabs.SelectedTab?.Text} – {DateTime.Now:g}");
        if (lv.Groups.Count > 0)
        {
            foreach (ListViewGroup g in lv.Groups)
            {
                sb.AppendLine().AppendLine($"[{g.Header}]");
                foreach (ListViewItem it in g.Items) sb.AppendLine($"{it.Text}: {it.SubItems[1].Text}");
            }
        }
        else
        {
            foreach (ListViewItem it in lv.Items)
                sb.AppendLine(string.Join("  |  ", it.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(s => s.Text)));
        }
        Clipboard.SetText(sb.ToString());
        lblStatus.Text = "In die Zwischenablage kopiert.";
    }

    static string Join(IEnumerable<IPAddress> addresses) => string.Join(", ", addresses.Select(a => a.ToString()));

    static string TypeName(NetworkInterfaceType t) => t switch
    {
        NetworkInterfaceType.Ethernet => "Ethernet (LAN)",
        NetworkInterfaceType.Wireless80211 => "WLAN",
        NetworkInterfaceType.Ppp => "PPP / VPN",
        NetworkInterfaceType.Tunnel => "Tunnel",
        _ => t.ToString(),
    };

    static string Status(OperationalStatus s) => s switch
    {
        OperationalStatus.Up => "Verbunden",
        OperationalStatus.Down => "Getrennt",
        OperationalStatus.NotPresent => "Nicht vorhanden",
        OperationalStatus.Dormant => "Ruhend",
        _ => s.ToString(),
    };

    static string? FormatMac(PhysicalAddress mac)
    {
        var b = mac.GetAddressBytes();
        return b.Length == 0 ? null : string.Join("-", b.Select(x => x.ToString("X2")));
    }

    static string FormatBps(long bps) =>
        bps >= 1_000_000_000 ? $"{bps / 1e9:0.##} Gbit/s" :
        bps >= 1_000_000 ? $"{bps / 1e6:0.#} Mbit/s" : $"{bps / 1e3:0} kbit/s";

    static string FormatBytes(long b) =>
        b >= 1L << 30 ? $"{b / (double)(1L << 30):0.00} GB" :
        b >= 1L << 20 ? $"{b / (double)(1L << 20):0.0} MB" : $"{b / 1024.0:0} KB";

    static string FormatMbps(double v) => v >= 100 ? $"{v:0} Mbit/s" : $"{v:0.0} Mbit/s";

    static string CountryName(string code)
    {
        try { return $"{new RegionInfo(code).DisplayName} ({code})"; }
        catch { return code; }
    }
}
