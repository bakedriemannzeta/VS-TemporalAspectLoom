using ProtoBuf;
using Vintagestory.API.MathTools;

namespace TemporalAspectLoom
{
    [ProtoContract]
    public class PadEnteredPacket
    {
        [ProtoMember(1)] public int X;
        [ProtoMember(2)] public int Y;
        [ProtoMember(3)] public int Z;
        [ProtoMember(4)] public int Dim;

        public BlockPos ToPos() => new BlockPos(X, Y, Z, Dim);
    }

    [ProtoContract]
    public class OpenCharSelPacket
    {
        [ProtoMember(1)] public int X;
        [ProtoMember(2)] public int Y;
        [ProtoMember(3)] public int Z;
        [ProtoMember(4)] public int Dim;

        public BlockPos ToPos() => new BlockPos(X, Y, Z, Dim);
    }

    [ProtoContract]
    public class CharSelClosedPacket
    {
        [ProtoMember(1)] public int X;
        [ProtoMember(2)] public int Y;
        [ProtoMember(3)] public int Z;
        [ProtoMember(4)] public int Dim;

        public BlockPos ToPos() => new BlockPos(X, Y, Z, Dim);
    }
}