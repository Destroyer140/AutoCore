using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Game.Tests.Packets;

using AutoCore.Game.Packets.Sector;

[TestClass]
public class UseObjectPacketTests
{
    // Builds a 0x2072 body exactly as the client sends it AFTER the dispatcher strips the 4-byte opcode
    // (verified vs DoClickInteraction @0x00916740): +0x00 unused(4), +0x04 TFID{coid i64, global bool, 7 pad},
    // +0x18 objectiveId(i32).
    private static byte[] BuildBody(long coid, bool global, int objectiveId)
    {
        var body = new byte[24];
        BitConverter.GetBytes(coid).CopyTo(body, 4);          // +0x04 coid int64
        body[12] = (byte)(global ? 1 : 0);                    // +0x0c global
        BitConverter.GetBytes(objectiveId).CopyTo(body, 20);  // +0x18 objective id
        return body;
    }

    private static UseObjectPacket ReadBody(byte[] body)
    {
        var packet = new UseObjectPacket();
        using var ms = new MemoryStream(body);
        using var reader = new BinaryReader(ms);
        packet.Read(reader);
        return packet;
    }

    /// <summary>
    /// Regression for the v278 Rogers break: a GLOBAL map-NPC target (MapNpcIdentity coid at 0x5000_0000,
    /// Global=true) must resolve to its real coid — NOT to the Global byte, which the pre-fix misaligned
    /// parse read as Target.Coid=1 (short-circuiting the old ResolveTargetCoid hack).
    /// </summary>
    [TestMethod]
    public void Read_GlobalNpcTarget_ResolvesRealCoid()
    {
        const long rogersCoid = 0x5000_2532L;
        var packet = ReadBody(BuildBody(rogersCoid, global: true, objectiveId: -1));

        Assert.AreEqual(rogersCoid, packet.Target.Coid,
            "0x2072 target must be the object's real coid; pre-fix this read the Global byte as coid=1.");
        Assert.IsTrue(packet.Target.Global, "A global map NPC must parse Global=true.");
        Assert.AreEqual(-1, packet.ObjectiveId);
    }

    /// <summary>Pre-v278 local NPC (Global=false, low coid) must still resolve its real coid.</summary>
    [TestMethod]
    public void Read_LocalNpcTarget_ResolvesRealCoid()
    {
        const long localCoid = 18098L; // the historical local Rogers coid
        var packet = ReadBody(BuildBody(localCoid, global: false, objectiveId: 42));

        Assert.AreEqual(localCoid, packet.Target.Coid);
        Assert.IsFalse(packet.Target.Global);
        Assert.AreEqual(42, packet.ObjectiveId);
    }
}
