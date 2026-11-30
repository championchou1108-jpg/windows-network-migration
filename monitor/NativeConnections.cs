using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace OpenAIProxyMonitor
{
    internal static class NativeConnections
    {
        internal const string Label = "本机直连";
        private const int InsufficientBuffer = 122, TcpTableOwnerPidAll = 5, Established = 5, Data = 1;

        public static bool HasTunnel()
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(i => i.OperationalStatus == OperationalStatus.Up &&
                (i.Name.IndexOf("Mihomo", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 i.Description.IndexOf("Wintun", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 i.NetworkInterfaceType == NetworkInterfaceType.Tunnel));
        }

        public static bool CanObserveCodex()
        {
            using (var internet = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
            {
                if (internet != null && ((internet.GetValue("ProxyEnable") is int && (int)internet.GetValue("ProxyEnable") != 0) ||
                    !string.IsNullOrWhiteSpace(internet.GetValue("AutoConfigURL") as string))) return false;
            }
            var relays = Process.GetProcessesByName("ProxyBridge_CLI");
            foreach (var relay in relays) relay.Dispose();
            if (relays.Length == 0) return true;
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                @"CodexBitBrowserProxy\profiles\Codex-BitBrowser.pbprofile");
            using (var file = new FileStream(profile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(file))
            {
                var config = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
                foreach (var rule in (System.Collections.IEnumerable)config["ProxyRules"])
                {
                    var values = (Dictionary<string, object>)rule;
                    if (!Convert.ToBoolean(values["IsEnabled"], CultureInfo.InvariantCulture) ||
                        !string.Equals(Convert.ToString(values["Action"]), "PROXY", StringComparison.OrdinalIgnoreCase)) continue;
                    var process = Convert.ToString(values["ProcessName"]);
                    if (process == "*" || process.IndexOf("codex", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        process.IndexOf("ChatGPT.exe", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                }
            }
            return true;
        }

        public static ObservedConnection[] Read()
        {
            var pids = new HashSet<int>();
            foreach (var p in Process.GetProcessesByName("codex").Concat(Process.GetProcessesByName("ChatGPT")))
                using (p)
                {
                    try
                    {
                        string file = p.MainModule.FileName;
                        if (file.IndexOf(@"\OpenAI\Codex\bin\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            file.IndexOf(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0) pids.Add(p.Id);
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                }

            if (pids.Count == 0) return new ObservedConnection[0];
            var observed = new List<ObservedConnection>();
            ReadFamily(2, pids, observed);
            ReadFamily(23, pids, observed);
            return observed.ToArray();
        }

        private static void ReadFamily(int family, HashSet<int> pids, List<ObservedConnection> observed)
        {
            int size = 0;
            var required = GetExtendedTcpTable(null, ref size, false, family, TcpTableOwnerPidAll, 0);
            if (required != InsufficientBuffer || size < 4) return;
            var table = new byte[size];
            var result = GetExtendedTcpTable(table, ref size, false, family, TcpTableOwnerPidAll, 0);
            if (result == InsufficientBuffer)
            {
                table = new byte[size];
                result = GetExtendedTcpTable(table, ref size, false, family, TcpTableOwnerPidAll, 0);
            }
            if (result != 0) throw new System.ComponentModel.Win32Exception((int)result);
            bool ipv6 = family == 23;
            int stride = ipv6 ? 56 : 24;
            int count = BitConverter.ToInt32(table, 0);
            for (int i = 0, pos = 4; i < count && pos + stride <= table.Length; i++, pos += stride)
            {
                var pid = BitConverter.ToInt32(table, pos + stride - 4);
                if (!pids.Contains(pid) || BitConverter.ToInt32(table, pos + (ipv6 ? 48 : 0)) != Established) continue;
                if (Port(table, pos + (ipv6 ? 44 : 16)) != 443) continue;
                var local = ReadAddress(table, pos + (ipv6 ? 0 : 4), ipv6);
                var remote = ReadAddress(table, pos + (ipv6 ? 24 : 12), ipv6);
                if (!IsExternal(remote)) continue;
                var native = new byte[stride - 4];
                if (ipv6)
                {
                    Buffer.BlockCopy(table, pos + 48, native, 0, 4);
                    Buffer.BlockCopy(table, pos, native, 4, 48);
                }
                else Buffer.BlockCopy(table, pos, native, 0, native.Length);
                var c = new ObservedConnection {
                    Id = pid + "|" + local + "|" + Port(table, pos + (ipv6 ? 20 : 8)) + "|" + remote,
                    Route = Label
                };
                c.HasCounters = ReadBytes(native, ipv6, out c.Upload, out c.Download);
                observed.Add(c);
            }
        }

        private static IPAddress ReadAddress(byte[] row, int pos, bool ipv6)
        {
            var data = new byte[ipv6 ? 16 : 4];
            Buffer.BlockCopy(row, pos, data, 0, data.Length);
            return new IPAddress(data);
        }

        private static int Port(byte[] bytes, int offset) { return (bytes[offset] << 8) + bytes[offset + 1]; }

        internal static bool IsExternal(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal ||
                address.IsIPv6Multicast || address.IsIPv6SiteLocal) return false;
            var bytes = address.GetAddressBytes();
            return bytes.Length == 16 ? (bytes[0] & 0xfe) != 0xfc : bytes[0] > 0 && bytes[0] < 224 &&
                bytes[0] != 10 && !(bytes[0] == 192 && bytes[1] == 168) && !(bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) &&
                !(bytes[0] == 169 && bytes[1] == 254);
        }

        private static bool ReadBytes(byte[] row, bool ipv6, out long upload, out long download)
        {
            upload = download = 0;
            var enabled = new byte[1];
            // TCP_ESTATS_DATA_ROD_v0 is 96 bytes with native x64 alignment.
            var bytes = new byte[96];
            uint error = ipv6 ? GetPerTcp6ConnectionEStats(row, Data, enabled, 0, 1, IntPtr.Zero, 0, 0, bytes, 0, bytes.Length) :
                GetPerTcpConnectionEStats(row, Data, enabled, 0, 1, IntPtr.Zero, 0, 0, bytes, 0, bytes.Length);
            if (error != 0) return false;
            if (enabled[0] == 0)
            {
                enabled[0] = 1;
                if (ipv6) SetPerTcp6ConnectionEStats(row, Data, enabled, 0, 1, 0);
                else SetPerTcpConnectionEStats(row, Data, enabled, 0, 1, 0);
                return false;
            }
            upload = BitConverter.ToInt64(bytes, 0);
            download = BitConverter.ToInt64(bytes, 16);
            return true;
        }

        [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size, bool ordered, int family, int tableClass, int reserved);
        [DllImport("iphlpapi.dll")] private static extern uint GetPerTcpConnectionEStats(byte[] row, int type, [Out] byte[] rw, int rwv, int rws, IntPtr ros, int rosv, int ross, [Out] byte[] rod, int rodv, int rods);
        [DllImport("iphlpapi.dll")] private static extern uint GetPerTcp6ConnectionEStats(byte[] row, int type, [Out] byte[] rw, int rwv, int rws, IntPtr ros, int rosv, int ross, [Out] byte[] rod, int rodv, int rods);
        [DllImport("iphlpapi.dll")] private static extern uint SetPerTcpConnectionEStats(byte[] row, int type, byte[] rw, int version, int size, int offset);
        [DllImport("iphlpapi.dll")] private static extern uint SetPerTcp6ConnectionEStats(byte[] row, int type, byte[] rw, int version, int size, int offset);
    }
}
