using System.Collections.Generic;
using ProtoBuf;

namespace TemporalAspectLoom
{
    [ProtoContract]
    public class SyncXSkillsPacket
    {
        [ProtoMember(1)]
        public List<SkillSyncEntry> Skills { get; set; } = new List<SkillSyncEntry>();
    }

    [ProtoContract]
    public class SkillSyncEntry
    {
        [ProtoMember(1)]
        public int SkillId { get; set; }

        [ProtoMember(2)]
        public int Level { get; set; }

        [ProtoMember(3)]
        public float Experience { get; set; }

        [ProtoMember(4)]
        public float RequiredExperience { get; set; }

        [ProtoMember(5)]
        public int AbilityPoints { get; set; }

        [ProtoMember(6)]
        public List<AbilitySyncEntry> Abilities { get; set; } = new List<AbilitySyncEntry>();
    }

    [ProtoContract]
    public class AbilitySyncEntry
    {
        [ProtoMember(1)]
        public int AbilityId { get; set; }

        [ProtoMember(2)]
        public int Tier { get; set; }
    }
}