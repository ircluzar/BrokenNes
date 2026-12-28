using System;

namespace NesEmulator
{
    /// <summary>
    /// A NES savestate taken on a foreign CPU (the instruction-set walls): the 6502 register view for a hot-swap or a load into another core, plus the
    /// chip's whole state and the adapter board's latches as one blob, so the state reloads exactly on the core that saved it. NES.LoadState hands
    /// SetState a JsonElement; the walls used to accept only a CpuSharedState, so a load left the CPU as it was (fuzz: undo-mismatch on Z80 / M68K).
    /// </summary>
    public sealed class BlobCpuState : CpuSharedState
    {
        public string? core { get; set; }
        public string? blob { get; set; }

        public static BlobCpuState Make(string core, Action<System.IO.BinaryWriter> save)
        {
            using var ms = new System.IO.MemoryStream();
            using (var w = new System.IO.BinaryWriter(ms)) save(w);
            return new BlobCpuState { core = core, blob = Convert.ToBase64String(ms.ToArray()) };
        }

        /// <summary>Restores the core's own blob (true), or gives the 6502 register view of another core's state in <paramref name="shared"/>.</summary>
        public static bool TryLoad(object state, string core, Action<System.IO.BinaryReader> load, out CpuSharedState? shared)
        {
            shared = state as CpuSharedState;
            string? b64 = null;
            if (state is BlobCpuState own && own.core == core) b64 = own.blob;
            else if (state is System.Text.Json.JsonElement je)
            {
                if (je.TryGetProperty("core", out var jc) && jc.ValueKind == System.Text.Json.JsonValueKind.String && jc.GetString() == core
                    && je.TryGetProperty("blob", out var jb) && jb.ValueKind == System.Text.Json.JsonValueKind.String) b64 = jb.GetString();
                else
                {
                    int I(string n, int d) => je.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt32() : d;
                    bool B(string n) => je.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True;
                    shared = new CpuSharedState { A = (byte)I("A", 0), X = (byte)I("X", 0), Y = (byte)I("Y", 0), status = (byte)I("status", 0x24), PC = (ushort)I("PC", 0), SP = (ushort)I("SP", 0xFD), irqRequested = B("irqRequested"), nmiRequested = B("nmiRequested") };
                }
            }
            if (b64 == null) return false;
            using var r = new System.IO.BinaryReader(new System.IO.MemoryStream(Convert.FromBase64String(b64)));
            load(r); return true;
        }
    }
}
