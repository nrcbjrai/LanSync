using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows.Forms;

namespace LanSync
{
    public static class Program
    {
        private static readonly int[] CandidatePorts = { 45778, 39778, 29778, 19778, 55778 };

        [STAThread]
        public static void Main(string[] args)
        {
            int requestedPort = 0;
            string machineName = Environment.MachineName;
            bool noUi = false;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length)
                {
                    int p;
                    if (int.TryParse(args[++i], out p)) requestedPort = p;
                }
                else if (args[i] == "--name" && i + 1 < args.Length)
                {
                    machineName = args[++i];
                }
                else if (args[i] == "--no-ui")
                {
                    noUi = true;
                }
            }

            // If no explicit port was requested, check if LanSync is already running on a candidate port
            if (requestedPort == 0 && !noUi)
            {
                foreach (int cp in CandidatePorts)
                {
                    if (IsLanSyncRunningOnPort(cp))
                    {
                        OpenAppWindow(cp);
                        return;
                    }
                }
            }

            string instanceId = Guid.NewGuid().ToString("N").Substring(0, 12);
            var peerClient = new PeerClient();

            int[] portsToTry = requestedPort > 0 ? new[] { requestedPort } : CandidatePorts;
            int boundPort = 0;
            DiscoveryService discovery = null;
            SimpleHttpServer server = null;
            Exception lastEx = null;

            foreach (int p in portsToTry)
            {
                try
                {
                    var d = new DiscoveryService(instanceId, machineName, p);
                    var s = new SimpleHttpServer(p, instanceId, machineName, d, peerClient);
                    s.Start();
                    boundPort = p;
                    discovery = d;
                    server = s;
                    break;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                }
            }

            if (server == null)
            {
                string errMsg = "Failed to start LanSync server on any port.\n\n" + (lastEx != null ? lastEx.Message : "Unknown error");
                if (noUi)
                {
                    Console.Error.WriteLine(errMsg);
                    Environment.Exit(1);
                }
                else
                {
                    MessageBox.Show(errMsg, "LanSync Startup Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return;
            }

            discovery.Start();

            if (noUi)
            {
                Console.WriteLine("LanSync listening on port " + boundPort + " (" + machineName + ")");
                var mre = new ManualResetEvent(false);
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; mre.Set(); };
                mre.WaitOne();
                discovery.Dispose();
                server.Dispose();
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var trayIcon = new NotifyIcon();
            trayIcon.Icon = SystemIcons.Application;
            trayIcon.Text = "LanSync (" + machineName + " :" + boundPort + ")";
            trayIcon.Visible = true;

            var menu = new ContextMenuStrip();
            var openItem = new ToolStripMenuItem("Open LanSync");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += (s, e) => OpenAppWindow(boundPort);

            var ips = string.Join(", ", DiscoveryService.GetLocalIPv4Addresses().ToArray());
            var infoItem = new ToolStripMenuItem("LAN: " + ips + ":" + boundPort) { Enabled = false };

            var exitItem = new ToolStripMenuItem("Exit LanSync");
            exitItem.Click += (s, e) =>
            {
                trayIcon.Visible = false;
                discovery.Dispose();
                server.Dispose();
                Application.Exit();
            };

            menu.Items.Add(openItem);
            menu.Items.Add(infoItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);
            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += (s, e) => OpenAppWindow(boundPort);

            OpenAppWindow(boundPort);
            Application.Run();
        }

        private static bool IsLanSyncRunningOnPort(int port)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/api/peer/info");
                req.Method = "GET";
                req.Timeout = 600;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    return resp.StatusCode == HttpStatusCode.OK;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void OpenAppWindow(int port)
        {
            string url = "http://127.0.0.1:" + port + "/";
            string[] edgeCandidates =
            {
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
            };

            foreach (var edge in edgeCandidates)
            {
                if (File.Exists(edge))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = edge,
                            Arguments = "--app=" + url + " --window-size=1280,820",
                            UseShellExecute = false
                        });
                        return;
                    }
                    catch { }
                }
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }
}
