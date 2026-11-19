using FeigeCore.Protocol;

namespace FeigeCore.Tests;

public class PbTests
{
    [Fact]
    public void WriterAndParserRoundTrip()
    {
        var bytes = new PbWriter().Varint(1, 16001).Str(3, "1.1.4").Kv(15, "k", "v").ToArray();
        var fields = Pb.Parse(bytes);
        Assert.Equal(16001UL, fields.First(1)!.Value.Varint);
        Assert.Equal("1.1.4", fields.First(3)!.Value.Text);
        Assert.Equal("v", fields.Map(15)["k"]);
    }
}
