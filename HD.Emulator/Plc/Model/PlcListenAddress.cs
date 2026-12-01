using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HD.Emulator.Plc.Model
{
    /// <summary>
    /// PLC 리슨 IP 해석. HSL(McBinary) 서버는 특정 IP 하나에 묶을 수 없고 IPv4 전체(0.0.0.0) 또는 IPv6 전체(::) 중 하나로만 받는다.
    /// - IPv4 주소(127.0.0.1 · 0.0.0.0 · 이 PC 의 IPv4) → IPv4 리슨
    /// - localhost · IPv6 주소(::1 · :: · 이 PC 의 IPv6) → IPv6 리슨 (커넥터가 localhost 로 접속하면 ::1 로 들어오기 때문)
    /// 이 PC 에 없는 주소는 거부한다(다른 PC 주소를 넣고 연결이 안 된다고 헤매지 않게).
    /// </summary>
    public static class PlcListenAddress
    {
        public static bool TryResolve(string text, out bool ipv6, out string error)
        {
            ipv6 = false;
            error = "";
            string ip = (text ?? "").Trim();
            if (ip.Length == 0) { error = "IP 를 입력하세요"; return false; }
            if (string.Equals(ip, "localhost", StringComparison.OrdinalIgnoreCase)) { ipv6 = true; return true; }
            if (!IPAddress.TryParse(ip, out var addr)) { error = "IP 형식이 올바르지 않습니다"; return false; }

            ipv6 = addr.AddressFamily == AddressFamily.InterNetworkV6;
            if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any))
                return true;

            bool local = NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(u => u.Address.Equals(addr));
            if (!local) { error = $"이 PC 의 주소가 아닙니다 ({ip})"; return false; }
            return true;
        }
    }
}
