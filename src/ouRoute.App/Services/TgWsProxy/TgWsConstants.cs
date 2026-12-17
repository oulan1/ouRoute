using System.Text;

namespace ouRoute.App.Services.TgWsProxy;

public static class TgWsConstants
{
    public const int HandshakeLen = 64;
    public const int SkipLen = 8;
    public const int PrekeyLen = 32;
    public const int KeyLen = 32;
    public const int IvLen = 16;
    public const int ProtoTagPos = 56;
    public const int DcIdxPos = 60;
    public const int DefaultBufferSize = 256 * 1024;
    public const int DefaultPoolSize = 4;

    public const uint ProtoAbridged = 0xEFEFEFEF;
    public const uint ProtoIntermediate = 0xEEEEEEEE;
    public const uint ProtoPaddedIntermediate = 0xDDDDDDDD;

    public const string WsPath = "/apiws";
    public const string WsPathTest = "/apiws_test";
    public const string DomainFrontingSni = "sprinthost.ru";

    public static readonly string[] CloudflareAnycastIps =
    [
        "104.16.132.229",
        "104.16.133.229",
        "172.67.70.11",
        "104.21.48.84"
    ];

    public static readonly IReadOnlyDictionary<int, string> DcRedirects = new Dictionary<int, string>
    {
        [2] = "149.154.167.220",
        [4] = "149.154.167.220"
    };

    public static readonly IReadOnlyDictionary<int, string> DcDefaultIps = new Dictionary<int, string>
    {
        [1] = "149.154.175.50",
        [2] = "149.154.167.51",
        [3] = "149.154.175.100",
        [4] = "149.154.167.91",
        [5] = "149.154.171.5",
        [203] = "91.105.192.100"
    };

    public static readonly IReadOnlyDictionary<int, string> DcTestIps = new Dictionary<int, string>
    {
        [1] = "149.154.175.10",
        [2] = "149.154.167.40",
        [3] = "149.154.175.117"
    };

    private static readonly string[] EncodedCfDomains =
    [
        "virkgj.com", "vmmzovy.com", "mkuosckvso.com", "zaewayzmplad.com", "twdmbzcm.com",
        "awzwsldi.com", "clngqrflngqin.com", "tjacxbqtj.com", "bxaxtxmrw.com", "dmohrsgmohcrwb.com",
        "vwbmtmoi.com", "khgrre.com", "ulihssf.com", "tmhqsdqmfpmk.com", "xwuwoqbm.com",
        "orgcnunpj.com", "zhkuldz.com", "zypoljnslxa.com", "efabnxaowuzs.com", "zaftuzsftqdq.com"
    ];

    public static readonly IReadOnlyList<string> DefaultCfProxyDomains =
        EncodedCfDomains.Select(DecodeCfDomain).ToArray();

    public static string DecodeCfDomain(string s)
    {
        if (!s.EndsWith(".com", StringComparison.Ordinal))
            return s;

        string p = s[..^4];
        int n = p.Count(char.IsLetter);
        var sb = new StringBuilder(p.Length + 6);
        foreach (char c in p)
        {
            if (char.IsLetter(c))
            {
                int baseCode = c > '`' ? 'a' : 'A';
                int shifted = ((c - baseCode - n) % 26 + 26) % 26 + baseCode;
                sb.Append((char)shifted);
            }
            else
            {
                sb.Append(c);
            }
        }
        sb.Append(".co.uk");
        return sb.ToString();
    }

    public static string[] GetWsDomains(int dc, bool isMedia)
    {
        if (dc == 203) dc = 2;
        return isMedia
            ? [$"kws{dc}-1.web.telegram.org", $"kws{dc}.web.telegram.org"]
            : [$"kws{dc}.web.telegram.org"];
    }

    public static bool IsReservedInitPrefix(ReadOnlySpan<byte> rnd)
    {
        if (rnd[0] == 0xEF) return true;
        if (rnd[4] == 0 && rnd[5] == 0 && rnd[6] == 0 && rnd[7] == 0) return true;

        uint first4 = (uint)((rnd[0] << 24) | (rnd[1] << 16) | (rnd[2] << 8) | rnd[3]);
        return first4 is
            0x48454144 or // HEAD
            0x504F5354 or // POST
            0x47455420 or // GET 
            0xEEEEEEEE or
            0xDDDDDDDD or
            0x16030102 or
            0x4F505449;   // OPTI
    }
}
