using System.Buffers.Binary;
using System.Text;

namespace NETWebServer.Protocols.Dns.Tests;

public class DnsMessageTests
{
    private static readonly byte[] Pointer = [0xC0, 12];

    private static byte[] Query(string name = "app.example", DnsRecordType type = DnsRecordType.A)
    {
        byte[] buffer = new byte[DnsMessage.MaxQueryBytes];
        return buffer[..DnsMessage.WriteQuery(buffer, 0x1234, name, type)];
    }

    private static byte[] Name(string name) =>
        [.. name.Split('.').SelectMany(l => (byte[])[(byte)l.Length, .. Encoding.ASCII.GetBytes(l)]), 0];

    private static byte[] Record(byte[] name, DnsRecordType type, uint ttl, byte[] data)
    {
        byte[] head = new byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(head, (ushort)type);
        head[3] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(4), ttl);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(8), (ushort)data.Length);
        return [.. name, .. head, .. data];
    }

    private static byte[] Answer(byte[] query, params byte[][] records)
    {
        byte[] answer = [.. query, .. records.SelectMany(r => r)];
        answer[2] = 0x81;
        answer[3] = 0x80;
        answer[7] = (byte)records.Length;
        return answer;
    }

    [Fact]
    public void Writes_a_query()
    {
        Assert.Equal((byte[])[0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, .. Name("app.example"), 0, 28, 0, 1], Query(type: DnsRecordType.Aaaa));
        Assert.Equal(Query("app.example"), Query("app.example."));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("a..b")]
    [InlineData("a\0b")]
    [InlineData("a b")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123.example")]
    public void Refuses_invalid_names(string name) => Assert.False(DnsMessage.IsValidName(name));

    [Fact]
    public void Reads_addresses_and_the_shortest_time()
    {
        byte[] query = Query();
        DnsAnswer answer = DnsMessage.Read(Answer(query, Record(Pointer, DnsRecordType.A, 300, [10, 0, 0, 1]), Record(Pointer, DnsRecordType.A, 60, [10, 0, 0, 2])), query);
        Assert.Equal(DnsStatus.Ok, answer.Status);
        Assert.Equal([[10, 0, 0, 1], [10, 0, 0, 2]], answer.Addresses);
        Assert.Equal(60u, answer.TtlSeconds);
    }

    [Fact]
    public void Follows_aliases_in_the_answer()
    {
        byte[] query = Query();
        DnsAnswer answer = DnsMessage.Read(Answer(query, Record(Pointer, DnsRecordType.Cname, 30, Name("real.example")), Record(Name("real.example"), DnsRecordType.A, 60, [10, 0, 0, 1])), query);
        Assert.Equal([[10, 0, 0, 1]], answer.Addresses);
        Assert.Equal(30u, answer.TtlSeconds);

        answer = DnsMessage.Read(Answer(query, Record(Pointer, DnsRecordType.Cname, 30, Name("real.example"))), query);
        Assert.Empty(answer.Addresses);
        Assert.Equal("real.example", answer.Alias);
    }

    [Fact]
    public void Ignores_records_about_other_names()
    {
        byte[] query = Query();
        DnsAnswer answer = DnsMessage.Read(Answer(query, Record(Name("bank.example"), DnsRecordType.A, 60, [6, 6, 6, 6])), query);
        Assert.Empty(answer.Addresses);
    }

    [Fact]
    public void Ignores_answers_to_other_questions()
    {
        byte[] query = Query();
        byte[] good = Answer(query, Record(Pointer, DnsRecordType.A, 60, [6, 6, 6, 6]));
        foreach (int position in (int[])[0, 1, 2, 13, query.Length - 3])
        {
            byte[] changed = [.. good];
            changed[position] ^= position == 2 ? (byte)0x80 : (byte)1;
            Assert.Equal(DnsStatus.NotOurs, DnsMessage.Read(changed, query).Status);
        }
    }

    [Fact]
    public void Reads_codes()
    {
        byte[] query = Query();
        byte[] answer = Answer(query);
        answer[3] = 0x83;
        Assert.Equal(DnsStatus.NoSuchName, DnsMessage.Read(answer, query).Status);
        answer[3] = 0x82;
        Assert.Equal(DnsStatus.ServerFailed, DnsMessage.Read(answer, query).Status);
        answer[2] |= 2;
        Assert.Equal(DnsStatus.Truncated, DnsMessage.Read(answer, query).Status);
    }

    [Fact]
    public void Survives_broken_answers()
    {
        byte[] query = Query();
        byte[] loop = Answer(query, Record([0xC0, (byte)query.Length], DnsRecordType.A, 60, [1, 1, 1, 1]));
        Assert.Equal(DnsStatus.Malformed, DnsMessage.Read(loop, query).Status);

        byte[] good = Answer(query, Record(Pointer, DnsRecordType.Cname, 9, Name("x.y")), Record(Name("x.y"), DnsRecordType.A, 60, [1, 2, 3, 4]));
        var random = new Random(1);
        for (int i = 0; i < 200_000; i++)
        {
            byte[] changed = good[..random.Next(good.Length + 1)];
            for (int j = random.Next(4); j > 0 && changed.Length > query.Length; j--)
            {
                changed[random.Next(4, changed.Length)] = (byte)random.Next(256);
            }

            DnsAnswer answer = DnsMessage.Read(changed, query);
            Assert.All(answer.Addresses, a => Assert.Equal(4, a.Length));
        }
    }
}
