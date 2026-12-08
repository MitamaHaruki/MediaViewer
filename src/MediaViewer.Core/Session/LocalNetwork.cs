using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MediaViewer.Core.Session;

/// <summary>この PC の IPv4 アドレスと、そのネットワークの範囲（サブネット）。</summary>
public sealed record LocalAddress(IPAddress Address, int PrefixLength)
{
    public bool Contains(IPAddress other) =>
        other.AddressFamily == AddressFamily.InterNetwork
        && (ToUInt32(Address) & Mask) == (ToUInt32(other) & Mask);

    private uint Mask => PrefixLength <= 0 ? 0u : PrefixLength >= 32 ? uint.MaxValue : uint.MaxValue << (32 - PrefixLength);

    private static uint ToUInt32(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
}

/// <summary>
/// 同じネットワークかどうかの判定（仕様決定事項 D30：接続できるのは同じネットワークの中だけ）。
/// この PC のどれかのアドレスと同じサブネットにある相手、または同じ PC（ループバック）だけを認める。
/// </summary>
public static class LocalNetwork
{
    /// <summary>
    /// 使える（接続している）ネットワークの IPv4 アドレス。仮想の経路（トンネル）とループバックは除く。
    /// ルーター（既定のゲートウェイ）につながっているネットワーク（ふだんの家庭や職場のネットワーク）を先に並べ、
    /// 仮想マシン用などのネットワークを後にする（画面に示すアドレス・QR コードに入れるアドレスの順）。
    /// </summary>
    public static IReadOnlyList<LocalAddress> GetAddresses()
    {
        var result = new List<(LocalAddress Address, bool HasGateway)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var properties = nic.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var unicast in properties.UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) continue;
                    // 自動で割り当てられた仮のアドレス（169.254.x.x）は、ほかの PC と通信できないことが多いので出さない
                    if (address.GetAddressBytes() is [169, 254, _, _]) continue;
                    result.Add((new LocalAddress(address, unicast.PrefixLength), hasGateway));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // 取れなければ空（同じ PC の中だけ）
        }
        // 並べ替えは安定（同じ種類の中では Windows が返した順のまま）
        return result.OrderByDescending(r => r.HasGateway).Select(r => r.Address).ToList();
    }

    public static bool IsSameNetwork(IPAddress remote, IReadOnlyList<LocalAddress> locals)
    {
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        return IPAddress.IsLoopback(remote) || locals.Any(l => l.Contains(remote));
    }

    /// <summary>招待（QR コード）に入れたアドレスのうち、こちらと同じネットワークにあるもの（入っていた順）。</summary>
    public static IReadOnlyList<IPAddress> SameNetworkOnly(IReadOnlyList<IPAddress> candidates, IReadOnlyList<LocalAddress> locals) =>
        candidates.Where(a => IsSameNetwork(a, locals)).ToList();
}
