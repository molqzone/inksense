using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace InkSense.Host;

internal static class Discovery
{
    private static string AdbPath()
    {
        foreach (var root in new[] { AppContext.BaseDirectory, Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk") })
        {
            if (root == null) continue;
            string path = Path.Combine(root, "platform-tools", "adb.exe");
            if (File.Exists(path)) return path;
        }
        return "adb.exe";
    }

    private static async Task<string> Command(string adb, string args, CancellationToken ct)
    {
        using var p = new Process
        {
            StartInfo = new(adb, "-d " + args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        p.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(5000);
        try
        {
            var stdout = p.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = p.StandardError.ReadToEndAsync(timeout.Token);
            await p.WaitForExitAsync(timeout.Token);
            return p.ExitCode == 0 ? (await stdout).Trim() : throw new IOException((await stderr).Trim());
        }
        catch (OperationCanceledException)
        {
            if (!p.HasExited) p.Kill();
            throw;
        }
    }

    public static async Task Adb(Action<string> status, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var adb = AdbPath();
                string rules = await Command(adb, "reverse --list", ct);
                foreach (int port in new[] { 19527, 19528 })
                {
                    string rule = $"tcp:{port} tcp:{port}";
                    if (!rules.Contains(rule, StringComparison.Ordinal))
                        await Command(adb, "reverse --no-rebind " + rule, ct);
                }
                status("USB 隧道已就绪");
            }
            catch (Win32Exception) { status("未找到 ADB · 请安装 Android 平台工具"); }
            catch (IOException e)
            {
                status(e.Message.Contains("unauthorized") ? "请在平板上授权 USB 调试" : "等待 USB 设备 · 请仅连接一台已授权平板");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { status("ADB 响应超时"); }
            await Task.Delay(2000, ct);
        }
    }

    public static async Task Broadcast(CancellationToken ct)
    {
        using var beacon = new UdpClient { EnableBroadcast = true };
        using var multicast = new UdpClient();
        multicast.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try { multicast.Client.Bind(new IPEndPoint(IPAddress.Any, 5353)); }
        catch (SocketException) { /* Android can also discover the UDP beacon. */ }
        var name = Environment.MachineName;
        var bytes = Encoding.UTF8.GetBytes($"ISKP1|19527|{name}");
        while (!ct.IsCancellationRequested)
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)) continue;
                foreach (var local in nic.GetIPProperties().UnicastAddresses)
                {
                    if (local.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var addr = local.Address.GetAddressBytes();
                    var mask = local.IPv4Mask.GetAddressBytes();
                    var broadcast = new IPAddress(addr.Zip(mask, (a, m) => (byte)(a | ~m)).ToArray());
                    try
                    {
                        await beacon.SendAsync(bytes, new IPEndPoint(broadcast, 19529), ct);
                        multicast.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, addr);
                        await multicast.SendAsync(Announcement(name, addr),
                            new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353), ct);
                    }
                    catch (SocketException) { /* The adapter may have disconnected. */ }
                }
            }
            await Task.Delay(2500, ct);
        }
    }

    // Unsolicited DNS-SD announcement. DNS numbers are network byte order, unlike ISKP.
    internal static byte[] Announcement(string name, byte[] address)
    {
        static byte[] Host(string value)
        {
            var bytes = new List<byte>();
            foreach (string label in value.Split('.'))
            {
                var chunk = Encoding.UTF8.GetBytes(label);
                bytes.Add((byte)chunk.Length);
                bytes.AddRange(chunk);
            }
            bytes.Add(0);
            return bytes.ToArray();
        }

        using var stream = new MemoryStream();
        void U16(int n) { stream.WriteByte((byte)(n >> 8)); stream.WriteByte((byte)n); }
        void Record(string owner, int type, byte[] data)
        {
            stream.Write(Host(owner));
            U16(type);
            U16(type == 12 ? 1 : 0x8001);
            U16(0); U16(10);
            U16(data.Length);
            stream.Write(data);
        }
        U16(0); U16(0x8400); U16(0); U16(4); U16(0); U16(0);
        const string service = "_inksense._udp.local";
        string instance = name + "." + service;
        string target = name + ".local";
        Record(service, 12, Host(instance));
        Record(instance, 33, [0, 0, 0, 0, 19527 >> 8, 19527 & 255, .. Host(target)]);
        Record(instance, 16, [3, (byte)'v', (byte)'=', (byte)'1']);
        Record(target, 1, address);
        return stream.ToArray();
    }
}
