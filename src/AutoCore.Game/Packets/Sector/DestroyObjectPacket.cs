namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;
using AutoCore.Game.Extensions;
using AutoCore.Game.Structures;

public class DestroyObjectPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.DestroyObject;

    // 4-byte prefix (blob +0x04). Exact meaning still unconfirmed; kept explicit.
    public int UnknownField { get; set; } = 0;

    // Victim object (blob +0x08). Client LookupByCoid target.
    public TFID ObjectId { get; set; }

    // --- Extended fields, RE'd from Net_HandleDestroyObject_0x2020 @0x008149c0 (v197) ---
    // The client handler reads the FLAT packet blob through +0x40. Our old 24-byte packet
    // (opcode + UnknownField + TFID) left everything past the TFID (+0x18) at zero, so:
    //   * the destroy-FX call (victim vtbl+0x258) got a zero tuple @+0x30..+0x3c, and
    //   * CompletelyDestroyObject ran with mode=0
    // => a param-less "clean remove" that pre-empts the physics debris swap => objects SNAP
    // out of existence. Ramming reaches the same CompletelyDestroyObject with mode=2 and
    // physics intact => proper crumble/debris. Disassembly-verified (QA pass): mode @+0x28,
    // flag @+0x40, FX tuple @+0x30..+0x3c, attacker TFID @+0x20/+0x24, victim @+0x08 are all
    // read straight from the packet blob (EAX = [ESP+0x44c] = param_1).
    //
    // Blob layout (offsets relative to the 4-byte opcode at +0x00):
    //   +0x04 UnknownField | +0x08 victim TFID(16) | +0x18 death | +0x1c force
    //   +0x20/+0x24 attacker TFID | +0x28 mode | +0x30..+0x3c FX tuple -> vtbl+0x258 | +0x40 flag

    /// <summary>
    /// CompletelyDestroyObject "mode" (blob +0x28). 2 = physics crumble/debris (matches the ram path);
    /// 0 = silent snap removal. Passed to the object's vtbl+0x50 death handler, so its exact effect is
    /// object-type-specific; 2 is the value the local ram-destruction path uses.
    /// </summary>
    public int DestroyMode { get; set; } = 2;

    // Destroy-FX tuple (blob +0x30..+0x3c) handed to victim vtbl+0x258 (the crumble FX). Retail sentinel
    // {-1, -1, 0, 0} == a null impactor TFID => generic omnidirectional crumble. INFERRED (Grok's
    // DAT_009cb8c0); if the crumble is wrong, live-capture the ram's tuple and adjust.
    public int FxParam0 { get; set; } = -1;
    public int FxParam1 { get; set; } = -1;
    public int FxParam2 { get; set; } = 0;
    public int FxParam3 { get; set; } = 0;

    public DestroyObjectPacket()
    {
    }

    public DestroyObjectPacket(TFID objectId)
    {
        ObjectId = objectId;
    }

    public override void Write(BinaryWriter writer)
    {
        writer.Write(UnknownField);        // +0x04
        writer.WriteTFID(ObjectId);        // +0x08 .. +0x17  victim TFID
        writer.Write(0);                   // +0x18  death
        writer.Write(0);                   // +0x1c  force
        // Attacker TFID (+0x20/+0x24). Left 0: the handler self-skips (returns without destroying) if this
        // equals the LOCAL player, so it must NOT be the shooting player. 0 never matches a real coid.
        writer.Write(0);                   // +0x20  attacker coid lo
        writer.Write(0);                   // +0x24  attacker coid hi
        writer.Write(DestroyMode);         // +0x28  mode (2 = crumble)
        writer.Write(0);                   // +0x2c  reserved/padding
        writer.Write(FxParam0);            // +0x30  FX tuple -> victim vtbl+0x258
        writer.Write(FxParam1);            // +0x34
        writer.Write(FxParam2);            // +0x38
        writer.Write(FxParam3);            // +0x3c
        writer.Write(0);                   // +0x40  flag
    }
}
