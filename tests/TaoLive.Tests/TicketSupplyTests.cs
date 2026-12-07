using TaoLive.Catalog;
using Xunit;

namespace TaoLive.Tests;

/// <summary>
/// 取票协议对拍测试：cKey 本地签名与参考实现逐字节一致（固定随机源黄金向量，
/// 向量来源：素材侧调研参考实现产出，旧线同向量同断言）。
/// 签名算法逐字节一致是取票成功的硬前提——错一字节服务端即拒票。
/// </summary>
public class TicketSupplyTests
{
    private static Func<int, byte[]> FixedRandom()
    {
        int idx = 0;
        return n =>
        {
            var b = new byte[n];
            for (int i = 0; i < n; i++) b[i] = (byte)((idx + i) & 0xFF);
            idx += n;
            return b;
        };
    }

    [Fact]
    public void Ckey_signature_matches_reference_byte_by_byte()
    {
        var ck = CkeyMinter.Create("2024078201", 1700000000, "00112233445566778899aabbccddeeff", FixedRandom());
        const string expect = "--01ni8d9JxziWOkUzGW0L-8zC7JA6zYlHfdtB11Kqv1LGpYA5BSlmTHHzkeO69rd4w9vSXz1Ot3AGwCrCZijM4fW4EnFabufOS9aSPwM3tTvUgz2xmUxLZUxqZ43Em5BwG0XOIBgvmtV3z0t98hGlDNK7u_OM7oqijAQd2-96nIv0KqaKkTlddVXPNEkdPc5HI9ylUHlZ5hr1-TAy6Ccdr6BT8ApN7sUDYgHylKL6TSuCpafdMLaZJlLJFEj_G4kOcIb8n8kyX-eh0LWAyowRPLh8NxX6ZI2d3ZLWib600I3cziSsDYqSiSJadsyGsPr8Ai-zZ5-0Pi0kozWi5JB3zDmdYJSFpRdWRTlqna4V5gc7P1JUcU1NZK4S66UE2L12MMqjDgJ4qTectmzzns2mx7hG5Z2xaIeePLPPn4KObpPzqeOFljcPcDFf3z5qfvd5TDXvH35kGjWPgT7Yb-D1bQsflwoAk";
        Assert.Equal(expect, ck);
    }

    [Fact]
    public void Ticket_url_carries_required_params()
    {
        var guid = "00112233445566778899aabbccddeeff";
        var url = CkeyMinter.BuildTicketUrl("2024078201", "2000247901", "hd", 1700000000, guid);
        Assert.StartsWith("https://bkliveinfo.ysp.cctv.cn/?", url);
        Assert.Contains("cnlid=2024078201", url);
        Assert.Contains("livepid=2000247901", url);
        Assert.Contains($"guid={guid}", url);
        Assert.Contains("defn=hd", url);
        Assert.Contains("otype=json", url);
    }
}
