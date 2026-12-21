using System.Numerics;
using Arena.Shared;
using Arena.Shared.Protocol;

namespace Arena.Tests;

public class ProtocolTests
{
    public static TheoryData<IMessage> AllMessages() => new()
    {
        new JoinRequest(Packets.ProtocolVersion),
        new InputMessage(42, InputFlags.Up | InputFlags.Left),
        new InputMessage(42, [InputFlags.Up, InputFlags.None, InputFlags.Left, InputFlags.Left, InputFlags.Down]),
        new Welcome(7, GameConstants.TickRate),
        new JoinRejected(RejectReason.ServerFull),
        new WorldUpdate(1234, [new PlayerState(1, new Vector2(-3.5f, 2.25f), 10), new PlayerState(2, Vector2.Zero, 0)]),
        new WorldUpdate(5, []),
        new PlayerLeft(3),
        new InputMessage(7, [PlayerInput.Firing(InputFlags.Up, new Vector2(0.6f, -0.8f), 123.5), new PlayerInput(InputFlags.Up)]),
        new WorldUpdate(9, [new PlayerState(2, Vector2.One, 4, health: 75, kills: 3), new PlayerState(3, Vector2.Zero, 1, health: 0)]),
        new Shot(40, 1, new Vector2(-6f, 0f), new Vector2(5.5f, 0.25f), 2),
        new Shot(41, 2, Vector2.Zero, new Vector2(0f, 25f), 0),
        new JoinRequest(Packets.ProtocolVersion, "MXwxfERlbW9fUGxheWVyfDE3OTc3MzAzNTA.q-2qVcIUkkJ63m"),
        new PlayerInfo(3, "Benny_Lizardo", isGuest: false),
        new PlayerInfo(12, "Guest 12", isGuest: true),
        new JoinRejected(RejectReason.LoggedInElsewhere),
        new JoinRejected(RejectReason.NotReserved),
        new MatchState(MatchPhase.Playing, 5400),
        new MatchState(MatchPhase.Waiting, 0),
        new MatchResults([new ResultRow(1, "Benny", 3, 1, false, false), new ResultRow(2, "Guest 2", 0, 3, true, true)]),
        new MatchResults([]),
        new MatchResults([new ResultRow(1, "Benny", 0, 0, false, true)], rated: false),
    };

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void EveryMessage_SurvivesARoundTrip(IMessage original)
    {
        byte[] bytes = Packets.Encode(original);

        Assert.True(Packets.TryDecode(bytes, out var decoded));
        Assert.Equal(original.Type, decoded!.Type);
        Assert.Equal(bytes, Packets.Encode(decoded));
    }

    [Fact]
    public void WorldUpdate_KeepsEveryValue()
    {
        var original = new WorldUpdate(99, [new PlayerState(4, new Vector2(1.5f, -2f), 77)]);
        Assert.True(Packets.TryDecode(Packets.Encode(original), out var decoded));

        var update = Assert.IsType<WorldUpdate>(decoded);
        Assert.Equal(99u, update.Tick);
        Assert.Equal(original.Players, update.Players);
    }

    [Fact]
    public void Messages_AreSmall()
    {
        // 1 type + 4 sequence + 1 count + 1 byte per input
        Assert.Equal(7, Packets.Encode(new InputMessage(1, InputFlags.Up)).Length);
        Assert.Equal(11, Packets.Encode(new InputMessage(9, new InputFlags[InputMessage.MaxInputs])).Length);
        // A firing input adds its aim (2) and view time (4).
        Assert.Equal(13, Packets.Encode(new InputMessage(1, [PlayerInput.Firing(InputFlags.None, Vector2.UnitX, 10)])).Length);

        // 1 type + 2 version + 1 length + the token's characters.
        Assert.Equal(4, Packets.Encode(new JoinRequest(Packets.ProtocolVersion)).Length);
        Assert.Equal(4 + 90, Packets.Encode(new JoinRequest(Packets.ProtocolVersion, new string('A', 90))).Length);
        // 1 type + 4 id + 1 guest + 1 length + name.
        Assert.Equal(7 + 5, Packets.Encode(new PlayerInfo(1, "Benny", false)).Length);

        var full = new PlayerState[GameConstants.MaxPlayers];
        for (int i = 0; i < full.Length; i++)
            full[i] = new PlayerState(i + 1, Vector2.One, 1);

        // 1 type + 4 tick + 1 count + 19 per player
        Assert.Equal(6 + 19 * GameConstants.MaxPlayers, Packets.Encode(new WorldUpdate(1, full)).Length);
    }

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void CutShortAtAnyLength_IsRejected(IMessage message)
    {
        byte[] bytes = Packets.Encode(message);
        for (int length = 0; length < bytes.Length; length++)
            Assert.False(Packets.TryDecode(bytes.AsSpan(0, length), out _), $"accepted first {length} bytes");
    }

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void ExtraBytesAtTheEnd_AreRejected(IMessage message)
    {
        byte[] bytes = [.. Packets.Encode(message), 0];
        Assert.False(Packets.TryDecode(bytes, out _));
    }

    [Theory]
    [InlineData(new byte[] { 0 })]
    [InlineData(new byte[] { 99, 1, 2 })]
    [InlineData(new byte[] { 255 })]
    public void UnknownType_IsRejected(byte[] bytes)
    {
        Assert.False(Packets.TryDecode(bytes, out _));
    }

    [Fact]
    public void OversizedPacket_IsRejected()
    {
        Assert.False(Packets.TryDecode(new byte[Packets.MaxPacketSize + 1], out _));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void WorldUpdate_WithBrokenNumbers_IsRejected(float bad)
    {
        var bytes = Packets.Encode(new WorldUpdate(1, [new PlayerState(1, new Vector2(bad, 0f), 0)]));
        Assert.False(Packets.TryDecode(bytes, out _));
    }

    [Fact]
    public void WorldUpdate_ClaimingTooManyPlayers_IsRejected()
    {
        // type, tick (4 bytes), then a player count larger than the arena allows
        byte[] bytes = [(byte)MessageType.WorldUpdate, 1, 0, 0, 0, GameConstants.MaxPlayers + 1];
        Assert.False(Packets.TryDecode(bytes, out _));
    }

    [Fact]
    public void InputMessage_KeepsEveryInput_NewestFirst()
    {
        var original = new InputMessage(10, [InputFlags.Up, InputFlags.Down, InputFlags.Left]);
        Assert.True(Packets.TryDecode(Packets.Encode(original), out var decoded));

        var input = Assert.IsType<InputMessage>(decoded);
        Assert.Equal(10u, input.Sequence);
        Assert.Equal(InputFlags.Up, input.Input);
        Assert.Equal(original.Inputs, input.Inputs);
    }

    [Theory]
    [InlineData(5u, 0)] // No inputs at all.
    [InlineData(9u, InputMessage.MaxInputs + 1)] // More than allowed.
    [InlineData(2u, 3)] // Would include sequence 0, which doesn't exist.
    public void InputMessage_WithABadCount_IsRejected(uint sequence, int count)
    {
        var bytes = new List<byte> { (byte)MessageType.Input };
        bytes.AddRange(BitConverter.GetBytes(sequence)); // Little-endian, like the protocol.
        bytes.Add((byte)count);
        bytes.AddRange(new byte[count]);

        Assert.False(Packets.TryDecode(bytes.ToArray(), out _));
    }

    [Fact]
    public void JoinRejected_WithUnknownReason_IsRejected()
    {
        Assert.False(Packets.TryDecode([(byte)MessageType.JoinRejected, 200], out _));
    }

    [Fact]
    public void RandomGarbage_NeverThrows()
    {
        var random = new Random(12345); // Fixed seed so any failure can be reproduced.
        for (int i = 0; i < 50_000; i++)
        {
            var bytes = new byte[random.Next(0, 80)];
            random.NextBytes(bytes);
            if (bytes.Length > 0 && random.Next(2) == 0)
                bytes[0] = (byte)random.Next(1, 18); // Often start with a real type to reach deeper code.

            Packets.TryDecode(bytes, out _); // Must return, never throw.
        }
    }
}
