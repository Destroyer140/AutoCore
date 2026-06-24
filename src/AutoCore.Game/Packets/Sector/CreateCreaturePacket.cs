namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Opcode 0x2013 — Net_HandleSpawnObject @ 0x0080af70 (MCP-verified).
/// Post-create calls FUN_004dbef0 into *(sector+0xE8F4); 0x2012 does not register reactions the same way.
/// Wire layout matches CreateSimpleObject (MCP-verified 2026-06-23): CBID @+4, TFID @+0x90/+0x94, flag @+0x98; 212 bytes total.
/// </summary>
public class CreateCreaturePacket : CreateSimpleObjectPacket
{
    public override GameOpcode Opcode => GameOpcode.CreateCreature;
}