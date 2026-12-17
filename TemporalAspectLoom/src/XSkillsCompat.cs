using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace TemporalAspectLoom
{
    public static class XSkillsCompat
    {
        private const BindingFlags AllInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private sealed class SkillContext
        {
            public object PlayerSkill;
            public Type PlayerSkillType;
            public object SkillDef;
            public int SkillId;
            public string SkillName;
            public int MinLevel;
            public int OldLevel;
            public float OldExp;
            public int NewLevel;
            public float NewExp;
            public float NewReqExp;
            public int LevelsLost;
            public int OldSpent;
            public int OldUnspent;
            public int OldTotalPoints;
            public int TargetTotalPoints;
            public int FinalUnspent;
            public List<AbilityContext> Abilities = new();
        }

        private sealed class AbilityContext
        {
            public SkillContext OwnerSkill;
            public object PlayerAbility;
            public object AbilityDef;
            public int AbilityId;
            public string Name;
            public int OldTier;
            public int Tier;
            public int MinLevel;
            public int LevelPerTier;
        }

        /// <summary>
        /// Server-side: reduces every xSkills / xLib skill's TOTAL cumulative XP across levels by fraction (e.g. 0.10f = 10%):
        /// - Uses Skill.GetRequiredExperience(int level, bool includePreviousLevels) for exact quadratic/logarithmic curves.
        /// - De-levels any skill whose remaining cumulative XP falls below its current level threshold.
        /// - Deducts 1 total skill point per level lost in that skill (targetTotal = oldTotal - levelsLost).
        /// - Pass A (global eligibility cascade across ALL skills): unlearns any perk tier no longer eligible
        ///   (own skill level, cross-skill level, prerequisite perk, or class/trait requirement).
        /// - Pass B (point budget): only when all remaining perks are eligible, if spent > targetTotal in a skill,
        ///   randomly unlearns 1 learned perk in that skill and immediately re-runs Pass A so dependent perks cascade
        ///   and refund their skill points.
        /// - Persists cleanly via XLevelingServer.SaveData() without duplicate-key warnings, and syncs exact
        ///   Level, Experience, RequiredExperience, AbilityPoints, and Ability Tiers live to the client HUD.
        /// </summary>
        public static bool ReduceAllSkillsExp(ICoreServerAPI sapi, IServerPlayer player, float fraction)
        {
            if (sapi == null || player?.Entity == null || fraction <= 0f) return false;

            try
            {
                object xLeveling = FindXLevelingModSystem(sapi);
                if (xLeveling == null)
                {
                    sapi.Logger.Notification("[TemporalAspectLoom] xLib / XLeveling not detected; skipping XP penalty.");
                    return false;
                }

                object serverApi = GetLevelingApi(xLeveling);
                object skillSet = FindPlayerSkillSetServer(player, serverApi);
                if (skillSet == null)
                {
                    sapi.Logger.Warning($"[TemporalAspectLoom] xLib detected, but PlayerSkillSet was not found for {player.PlayerName}.");
                    return false;
                }

                List<object> rawSkills = GetPlayerSkillsList(skillSet);
                if (rawSkills.Count == 0)
                {
                    sapi.Logger.Warning($"[TemporalAspectLoom] PlayerSkillSet found for {player.PlayerName}, but PlayerSkills list was empty.");
                    return false;
                }

                int minObservedLevel = int.MaxValue;
                foreach (object ps in rawSkills)
                {
                    int lv = GetIntMember(ps, "Level", 1);
                    if (lv < minObservedLevel) minObservedLevel = lv;
                }
                int defaultMinLevel = minObservedLevel <= 0 ? 0 : 1;

                float clampedFraction = Math.Clamp(fraction, 0f, 1f);
                var contexts = new List<SkillContext>();
                bool loggedFallbackOnce = false;
                bool anyXpReduced = false;

                // ==============================================================
                // PHASE 1: Snapshot ALL skills & compute exact cumulative XP drops
                // ==============================================================
                foreach (object pSkill in rawSkills)
                {
                    if (pSkill == null) continue;
                    Type pSkillType = pSkill.GetType();
                    object skillDef = GetObjectMember(pSkill, "Skill");
                    if (skillDef == null) continue;

                    int skillId = GetIntMember(skillDef, "Id", -1);
                    string skillName = GetSkillDisplayName(skillDef);
                    int oldLevel = GetIntMember(pSkill, "Level", defaultMinLevel);
                    float oldExp = GetFloatMember(pSkill, "Experience", 0f);
                    float currentReqExp = GetFloatMember(pSkill, "RequiredExperience", 0f);
                    int minLevel = GetSkillMinLevel(skillDef, defaultMinLevel);
                    if (oldLevel < minLevel) minLevel = oldLevel;

                    System.Func<int, float> reqForLevel = BuildRequiredExpLookup(
                        sapi, skillDef, oldLevel, currentReqExp, ref loggedFallbackOnce
                    );

                    double totalCumulativeXp = Math.Max(0.0, oldExp);
                    for (int lv = minLevel; lv < oldLevel; lv++)
                    {
                        float stepReq = reqForLevel(lv);
                        if (stepReq > 0f) totalCumulativeXp += stepReq;
                    }

                    int newLevel = oldLevel;
                    float newExp = oldExp;
                    float newReqExp = currentReqExp > 0f ? currentReqExp : reqForLevel(oldLevel);

                    if (totalCumulativeXp > 0.0001)
                    {
                        anyXpReduced = true;
                        double targetCumulativeXp = Math.Max(0.0, totalCumulativeXp * (1.0 - clampedFraction));
                        newLevel = minLevel;
                        double remainingXp = targetCumulativeXp;

                        while (newLevel < oldLevel)
                        {
                            float stepReq = reqForLevel(newLevel);
                            if (stepReq <= 0f) break;

                            if (remainingXp >= stepReq - 0.0001)
                            {
                                remainingXp -= stepReq;
                                newLevel++;
                            }
                            else
                            {
                                break;
                            }
                        }

                        newReqExp = reqForLevel(newLevel);
                        // Clamp strictly below newReqExp so XLib never auto-levels back up on rounding edge
                        if (newReqExp > 0.05f && remainingXp >= newReqExp - 0.01)
                        {
                            remainingXp = Math.Max(0.0, newReqExp - 0.01);
                        }
                        newExp = (float)Math.Max(0.0, remainingXp);
                    }

                    var ctx = new SkillContext
                    {
                        PlayerSkill = pSkill,
                        PlayerSkillType = pSkillType,
                        SkillDef = skillDef,
                        SkillId = skillId,
                        SkillName = skillName,
                        MinLevel = minLevel,
                        OldLevel = oldLevel,
                        OldExp = oldExp,
                        NewLevel = newLevel,
                        NewExp = newExp,
                        NewReqExp = newReqExp,
                        LevelsLost = Math.Max(0, oldLevel - newLevel),
                        OldUnspent = Math.Max(0, GetIntMember(pSkill, "AbilityPoints", 0))
                    };

                    ctx.Abilities = CollectAllAbilities(ctx);
                    ctx.OldSpent = ctx.Abilities.Sum(a => a.Tier);
                    ctx.OldTotalPoints = ctx.OldSpent + ctx.OldUnspent;
                    ctx.TargetTotalPoints = Math.Max(0, ctx.OldTotalPoints - ctx.LevelsLost);

                    contexts.Add(ctx);
                }

                if (!anyXpReduced)
                {
                    sapi.Logger.Notification($"[TemporalAspectLoom] xSkills check for {player.PlayerName}: no skills had >0 cumulative XP to reduce.");
                    return false;
                }

                // ==============================================================
                // PHASE 2: Apply ALL new levels, RequiredExperience, & XP first
                //          (writes backing fields directly to avoid auto-leveling
                //           or wiping abilities before our eligibility loop runs)
                // ==============================================================
                foreach (var ctx in contexts)
                {
                    ApplyLevelAndExpDirect(ctx.PlayerSkill, ctx.PlayerSkillType, ctx.NewLevel, ctx.NewExp, ctx.NewReqExp);
                }

                // ==============================================================
                // PHASE 3: Global Fixed-Point Eligibility & Point-Budget Loop
                // ==============================================================
                var rng = new Random();
                var removedPerksLog = new List<string>();
                int guard = 0;

                while (guard < 256)
                {
                    guard++;
                    bool anyChanged = false;

                    // Pass A: Remove ANY perk tier across ALL skills that is no longer eligible
                    foreach (var ctx in contexts)
                    {
                        foreach (var ab in ctx.Abilities)
                        {
                            while (ab.Tier > 0 && !IsTierEligible(skillSet, contexts, ctx, ab, ab.Tier, out string failReason))
                            {
                                int prevTier = ab.Tier;
                                int nextTier = ab.Tier - 1;
                                SetAbilityTierWithCallback(ab, nextTier);
                                ab.Tier = nextTier;
                                removedPerksLog.Add($"{ab.Name} ({ctx.SkillName} T{prevTier}->T{nextTier}, {failReason})");
                                anyChanged = true;
                            }
                        }
                    }

                    // Re-run Pass A immediately to catch cascading dependencies across all skills
                    if (anyChanged) continue;

                    // Pass B: All remaining perks are eligible.
                    // If a skill still has spent > TargetTotalPoints, randomly unlearn 1 learned perk
                    // in that skill (losing the 1 point for the lost level), then immediately re-run Pass A
                    // so any dependent perks invalidated by losing it cascade & refund their points!
                    foreach (var ctx in contexts)
                    {
                        int currentSpent = ctx.Abilities.Sum(a => a.Tier);
                        if (currentSpent > ctx.TargetTotalPoints)
                        {
                            var candidates = ctx.Abilities.Where(a => a.Tier > 0).ToList();
                            if (candidates.Count == 0) continue;

                            var chosen = candidates[rng.Next(candidates.Count)];
                            int prevTier = chosen.Tier;
                            int nextTier = chosen.Tier - 1;
                            SetAbilityTierWithCallback(chosen, nextTier);
                            chosen.Tier = nextTier;
                            removedPerksLog.Add($"{chosen.Name} ({ctx.SkillName} T{prevTier}->T{nextTier}, level lost)");
                            anyChanged = true;
                            break;
                        }
                    }

                    if (!anyChanged) break;
                }

                // ==============================================================
                // PHASE 4: Finalize Authoritative AbilityPoints, Level, & XP
                // ==============================================================
                var summaryLog = new List<string>();
                var refundedSkillsLog = new List<string>();
                var syncPacket = new SyncXSkillsPacket();

                foreach (var ctx in contexts)
                {
                    int finalSpent = ctx.Abilities.Sum(a => a.Tier);
                    int desiredUnspent = Math.Max(0, ctx.TargetTotalPoints - finalSpent);
                    ctx.FinalUnspent = desiredUnspent;

                    // Re-assert exact level, required XP, experience, and authoritative AbilityPoints
                    ApplyLevelAndExpDirect(ctx.PlayerSkill, ctx.PlayerSkillType, ctx.NewLevel, ctx.NewExp, ctx.NewReqExp);
                    SetIntMember(ctx.PlayerSkill, "AbilityPoints", desiredUnspent);

                    int actualLevel = GetIntMember(ctx.PlayerSkill, "Level", ctx.NewLevel);
                    float actualExp = GetFloatMember(ctx.PlayerSkill, "Experience", ctx.NewExp);
                    float actualReq = GetFloatMember(ctx.PlayerSkill, "RequiredExperience", ctx.NewReqExp);
                    int actualUnspent = GetIntMember(ctx.PlayerSkill, "AbilityPoints", desiredUnspent);

                    int baselineUnspentAfterLevelLoss = Math.Max(0, ctx.OldUnspent - ctx.LevelsLost);
                    int refundedDelta = actualUnspent - baselineUnspentAfterLevelLoss;
                    if (refundedDelta > 0 && ctx.Abilities.Any(a => a.Tier < a.OldTier))
                    {
                        refundedSkillsLog.Add($"{ctx.SkillName} (+{refundedDelta} pt)");
                    }

                    bool skillModified = ctx.LevelsLost > 0
                        || finalSpent != ctx.OldSpent
                        || Math.Abs(actualExp - ctx.OldExp) > 0.0001f
                        || actualUnspent != ctx.OldUnspent;

                    if (skillModified && ctx.SkillId >= 0)
                    {
                        var skillEntry = new SkillSyncEntry
                        {
                            SkillId = ctx.SkillId,
                            Level = actualLevel,
                            Experience = actualExp,
                            RequiredExperience = actualReq,
                            AbilityPoints = actualUnspent
                        };
                        foreach (var ab in ctx.Abilities)
                        {
                            if (ab.AbilityId >= 0)
                            {
                                skillEntry.Abilities.Add(new AbilitySyncEntry
                                {
                                    AbilityId = ab.AbilityId,
                                    Tier = ab.Tier
                                });
                            }
                        }
                        syncPacket.Skills.Add(skillEntry);
                    }

                    if (ctx.LevelsLost > 0 || finalSpent != ctx.OldSpent)
                    {
                        summaryLog.Add(
                            $"{ctx.SkillName}: Lv{ctx.OldLevel}({ctx.OldExp:F1})->Lv{actualLevel}({actualExp:F1}/{actualReq:F0}) " +
                            $"spent={ctx.OldSpent}->{finalSpent} targetTot={ctx.TargetTotalPoints} unspent={ctx.OldUnspent}->{actualUnspent}"
                        );
                    }
                    else if (Math.Abs(actualExp - ctx.OldExp) > 0.0001f)
                    {
                        summaryLog.Add($"{ctx.SkillName}: Lv{actualLevel} {ctx.OldExp:F1}->{actualExp:F1}/{actualReq:F0}");
                    }
                }

                // ==============================================================
                // PHASE 5: Persist Cleanly & Sync Live to Client HUD
                // ==============================================================
                string syncMethod = PersistAndSyncToClient(sapi, xLeveling, serverApi, player, contexts, syncPacket);

                string perkSummary = removedPerksLog.Count > 0
                    ? $" | Unlearned perks: {string.Join(", ", removedPerksLog)}"
                    : "";
                string refundSummary = refundedSkillsLog.Count > 0
                    ? $" | Refunded points: {string.Join(", ", refundedSkillsLog)}"
                    : "";

                sapi.Logger.Notification(
                    $"[TemporalAspectLoom] Reduced cumulative xSkills XP by {clampedFraction * 100f:F0}% for {player.PlayerName} (sync={syncMethod}): {string.Join(", ", summaryLog)}{perkSummary}{refundSummary}"
                );

                if (removedPerksLog.Count > 0)
                {
                    player.SendMessage(
                        GlobalConstants.GeneralChatGroup,
                        Lang.Get("temporalaspectloom:msg-xskills-perks-lost", string.Join(", ", removedPerksLog)),
                        EnumChatType.Notification
                    );
                }

                if (refundedSkillsLog.Count > 0)
                {
                    player.SendMessage(
                        GlobalConstants.GeneralChatGroup,
                        Lang.Get("temporalaspectloom:msg-xskills-points-refunded", string.Join(", ", refundedSkillsLog)),
                        EnumChatType.Notification
                    );
                }

                return true;
            }
            catch (Exception ex)
            {
                sapi.Logger.Warning($"[TemporalAspectLoom] Failed to apply xSkills XP penalty: {ex}");
                return false;
            }
        }

        /// <summary>
        /// Client-side: applies the authoritative server skill levels, XP, perk tiers, and AbilityPoints
        /// directly onto XLevelingClient.LocalPlayerSkillSet so the client HUD matches the server 1:1
        /// with zero ghost points and immediately spendable refunded points.
        /// </summary>
        public static void ApplyClientSync(ICoreClientAPI capi, SyncXSkillsPacket pkt)
        {
            if (capi == null || pkt?.Skills == null || pkt.Skills.Count == 0) return;

            try
            {
                object xLeveling = FindXLevelingModSystem(capi);
                if (xLeveling == null) return;

                object clientApi = GetLevelingApi(xLeveling);
                object skillSet = GetObjectMember(clientApi, "LocalPlayerSkillSet");

                if (skillSet == null && capi.World?.Player?.Entity?.SidedProperties?.Behaviors != null)
                {
                    foreach (EntityBehavior beh in capi.World.Player.Entity.SidedProperties.Behaviors)
                    {
                        if (beh != null && (beh.GetType().FullName == "XLib.XLeveling.PlayerSkillSet" || beh.GetType().Name == "PlayerSkillSet"))
                        {
                            skillSet = beh;
                            break;
                        }
                    }
                }

                if (skillSet == null) return;

                List<object> clientSkills = GetPlayerSkillsList(skillSet);
                var bySkillId = new Dictionary<int, object>();
                foreach (object ps in clientSkills)
                {
                    object sDef = GetObjectMember(ps, "Skill");
                    int id = sDef != null ? GetIntMember(sDef, "Id", -1) : -1;
                    if (id >= 0) bySkillId[id] = ps;
                }

                foreach (var entry in pkt.Skills)
                {
                    if (!bySkillId.TryGetValue(entry.SkillId, out object pSkill) || pSkill == null) continue;
                    Type pSkillType = pSkill.GetType();

                    // 1. Update ability tiers first (firing OnTierChanged if tier changed)
                    if (entry.Abilities != null && entry.Abilities.Count > 0)
                    {
                        var tierMap = new Dictionary<int, int>();
                        foreach (var a in entry.Abilities) tierMap[a.AbilityId] = a.Tier;

                        object rawAbilities = GetObjectMember(pSkill, "PlayerAbilities") ?? GetObjectMember(pSkill, "playerAbilities");
                        if (rawAbilities is IEnumerable enumerable)
                        {
                            foreach (object pa in enumerable)
                            {
                                if (pa == null) continue;
                                object abDef = GetObjectMember(pa, "Ability");
                                int abId = abDef != null ? GetIntMember(abDef, "Id", -1) : GetIntMember(pa, "Id", -1);
                                if (abId < 0 || !tierMap.TryGetValue(abId, out int targetTier)) continue;

                                int curTier = GetIntMember(pa, "Tier", 0);
                                if (curTier != targetTier)
                                {
                                    SetClientAbilityTierDirect(pa, abDef, curTier, targetTier);
                                }
                            }
                        }
                    }

                    // 2. Apply exact Level, RequiredExperience, Experience, and authoritative AbilityPoints
                    ApplyLevelAndExpDirect(pSkill, pSkillType, entry.Level, entry.Experience, entry.RequiredExperience);
                    SetIntMember(pSkill, "AbilityPoints", entry.AbilityPoints);
                }

                capi.Logger.Notification($"[TemporalAspectLoom] Synced {pkt.Skills.Count} xSkills entries on client HUD.");
            }
            catch (Exception ex)
            {
                capi.Logger.Warning($"[TemporalAspectLoom] Failed to apply client xSkills sync: {ex.Message}");
            }
        }

        // ======================================================================
        // Persistence & Network Sync (Safe SaveData + Ordered XLib + Custom Sync)
        // ======================================================================

        private static string PersistAndSyncToClient(
            ICoreServerAPI sapi,
            object xLeveling,
            object serverApi,
            IServerPlayer player,
            List<SkillContext> contexts,
            SyncXSkillsPacket syncPacket)
        {
            var actions = new List<string>();

            // 1. Clean any stale duplicate UID in DiscPlayerSkillSets (from online player) before SaveData()
            if (serverApi != null)
            {
                try
                {
                    if (GetObjectMember(serverApi, "PlayerSkillSets") is IDictionary onlineDict &&
                        GetObjectMember(serverApi, "DiscPlayerSkillSets") is IDictionary offlineDict &&
                        onlineDict.Contains(player.PlayerUID) &&
                        offlineDict.Contains(player.PlayerUID))
                    {
                        offlineDict.Remove(player.PlayerUID);
                        actions.Add("CleanedDupDiscKey");
                    }
                }
                catch { }

                try
                {
                    MethodInfo saveData = serverApi.GetType().GetMethod("SaveData", AllInstance, null, Type.EmptyTypes, null);
                    if (saveData != null)
                    {
                        saveData.Invoke(serverApi, null);
                        actions.Add("SaveData");
                    }
                }
                catch (Exception ex)
                {
                    sapi.Logger.Warning($"[TemporalAspectLoom] XLevelingServer.SaveData() failed: {ex.Message}");
                }
            }

            // 2. Send XLib's native packets in SAFE ORDER:
            //    PlayerAbilityPackage FIRST (frees points on client), THEN PlayerSkillPackage SECOND (updates level/XP).
            if (TrySendOrderedXLibPackages(sapi, xLeveling, serverApi, player, contexts, out int sentAb, out int sentSk))
            {
                actions.Add($"XLibOrdered(ab={sentAb},sk={sentSk})");
            }

            // 3. Send ClassChanger's authoritative SyncXSkillsPacket so client AbilityPoints, Level, XP,
            //    RequiredExperience, and Tiers are guaranteed 100% identical to the server.
            var modSys = sapi.ModLoader.GetModSystem<TemporalAspectLoomModSystem>();
            if (modSys?.ServerChannel != null && syncPacket.Skills.Count > 0)
            {
                modSys.ServerChannel.SendPacket(syncPacket, player);
                actions.Add($"SyncXSkillsPacket({syncPacket.Skills.Count})");
            }

            return actions.Count > 0 ? string.Join("+", actions) : "NONE";
        }

        private static bool TrySendOrderedXLibPackages(
            ICoreServerAPI sapi,
            object xLeveling,
            object serverApi,
            IServerPlayer player,
            List<SkillContext> contexts,
            out int sentAbilities,
            out int sentSkills)
        {
            sentAbilities = 0;
            sentSkills = 0;

            IServerNetworkChannel channel = FindServerChannel(serverApi) ?? FindServerChannel(xLeveling);
            if (channel == null) return false;

            Assembly xlibAsm = (serverApi ?? xLeveling).GetType().Assembly;
            Type abilityPkgType = xlibAsm.GetType("XLib.XLeveling.PlayerAbilityPackage");
            Type skillPkgType   = xlibAsm.GetType("XLib.XLeveling.PlayerSkillPackage");
            if (abilityPkgType == null || skillPkgType == null) return false;

            MethodInfo sendGeneric = typeof(IServerNetworkChannel)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                    m.Name == "SendPacket" &&
                    m.IsGenericMethodDefinition &&
                    m.GetParameters().Length == 2 &&
                    m.GetParameters()[1].ParameterType == typeof(IServerPlayer[]));
            if (sendGeneric == null) return false;

            MethodInfo sendAbPkg = sendGeneric.MakeGenericMethod(abilityPkgType);
            MethodInfo sendSkPkg = sendGeneric.MakeGenericMethod(skillPkgType);
            var targetPlayers = new IServerPlayer[] { player };

            // First pass: all modified PlayerAbilityPackages
            foreach (var ctx in contexts)
            {
                foreach (var ab in ctx.Abilities)
                {
                    if (ab.Tier == ab.OldTier) continue;
                    ConstructorInfo ctor = abilityPkgType.GetConstructor(AllInstance, null, new[] { ab.PlayerAbility.GetType() }, null);
                    if (ctor == null) continue;

                    object pkg = ctor.Invoke(new object[] { ab.PlayerAbility });
                    sendAbPkg.Invoke(channel, new object[] { pkg, targetPlayers });
                    sentAbilities++;
                }
            }

            // Second pass: all modified PlayerSkillPackages
            foreach (var ctx in contexts)
            {
                bool changed = ctx.LevelsLost > 0
                    || Math.Abs(ctx.NewExp - ctx.OldExp) > 0.0001f
                    || ctx.Abilities.Any(a => a.Tier != a.OldTier);
                if (!changed) continue;

                ConstructorInfo ctor = skillPkgType.GetConstructor(AllInstance, null, new[] { ctx.PlayerSkillType }, null);
                if (ctor == null) continue;

                object pkg = ctor.Invoke(new object[] { ctx.PlayerSkill });
                sendSkPkg.Invoke(channel, new object[] { pkg, targetPlayers });
                sentSkills++;
            }

            return sentAbilities > 0 || sentSkills > 0;
        }

        // ======================================================================
        // Exact XP Curve Lookup (Supports GetRequiredExperience(int, bool))
        // ======================================================================

        private static System.Func<int, float> BuildRequiredExpLookup(
            ICoreServerAPI sapi,
            object skillDef,
            int currentLevel,
            float currentReqExp,
            ref bool loggedFallbackOnce)
        {
            Type st = skillDef.GetType();

            // 1. Exact XLib Fork signature: Single GetRequiredExperience(Int32 level, Boolean includePreviousLevels = false)
            MethodInfo getReq2 = st.GetMethod(
                "GetRequiredExperience",
                AllInstance,
                null,
                new[] { typeof(int), typeof(bool) },
                null
            );

            if (getReq2 != null)
            {
                try
                {
                    float vCur  = Convert.ToSingle(getReq2.Invoke(skillDef, new object[] { currentLevel, false }));
                    float vNext = Convert.ToSingle(getReq2.Invoke(skillDef, new object[] { currentLevel + 1, false }));

                    if (currentReqExp > 0.1f)
                    {
                        float tol = Math.Max(1.0f, currentReqExp * 0.05f);
                        if (Math.Abs(vCur - currentReqExp) <= tol)
                        {
                            return lv => Convert.ToSingle(getReq2.Invoke(skillDef, new object[] { lv, false }));
                        }
                        if (Math.Abs(vNext - currentReqExp) <= tol)
                        {
                            return lv => Convert.ToSingle(getReq2.Invoke(skillDef, new object[] { lv + 1, false }));
                        }
                    }

                    if (vCur > 0f)
                    {
                        return lv => Convert.ToSingle(getReq2.Invoke(skillDef, new object[] { lv, false }));
                    }
                }
                catch { }
            }

            // 2. Fallback: 1-parameter GetRequiredExperience(int) or similar
            foreach (MethodInfo m in st.GetMethods(AllInstance))
            {
                if (m.IsSpecialName) continue;
                if (!m.Name.Contains("Exp", StringComparison.OrdinalIgnoreCase) &&
                    !m.Name.Contains("Required", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var ps = m.GetParameters();
                if (ps.Length != 1 || ps[0].ParameterType != typeof(int)) continue;
                if (m.ReturnType != typeof(float) && m.ReturnType != typeof(double) && m.ReturnType != typeof(int)) continue;

                try
                {
                    float vCur  = Convert.ToSingle(m.Invoke(skillDef, new object[] { currentLevel }));
                    float vNext = Convert.ToSingle(m.Invoke(skillDef, new object[] { currentLevel + 1 }));

                    if (currentReqExp > 0.1f)
                    {
                        float tol = Math.Max(1.0f, currentReqExp * 0.05f);
                        if (Math.Abs(vCur - currentReqExp) <= tol) return lv => Convert.ToSingle(m.Invoke(skillDef, new object[] { lv }));
                        if (Math.Abs(vNext - currentReqExp) <= tol) return lv => Convert.ToSingle(m.Invoke(skillDef, new object[] { lv + 1 }));
                    }
                }
                catch { }
            }

            // 3. Last-resort quadratic/linear fallback using Skill's configured ExpBase/ExpMult/ExpEquationValue
            float expBase = GetFloatMember(skillDef, "ExpBase", 100f);
            float expMult = GetFloatMember(skillDef, "ExpMult", 10f);
            float expVal  = GetFloatMember(skillDef, "ExpEquationValue", 0f);
            int minLv     = GetSkillMinLevel(skillDef, 1);

            if (!loggedFallbackOnce)
            {
                loggedFallbackOnce = true;
                sapi.Logger.Warning("[TemporalAspectLoom] Skill.GetRequiredExperience(int, bool) could not be calibrated; using quadratic fallback.");
            }

            return lv =>
            {
                int n = Math.Max(0, lv - minLv);
                return Math.Max(1f, (float)Math.Floor(expBase + expMult * n + expVal * n * n));
            };
        }

        // ======================================================================
        // Eligibility Evaluation (Level + Requirements + Cross-Skill + Prereqs)
        // ======================================================================

        private static bool IsTierEligible(
            object skillSet,
            List<SkillContext> allSkills,
            SkillContext ownerSkill,
            AbilityContext ab,
            int tier,
            out string failReason)
        {
            failReason = "";
            if (tier <= 0) return true;

            int currentLevel = GetIntMember(ownerSkill.PlayerSkill, "Level", ownerSkill.NewLevel);

            int reqLevel = GetRequiredLevelForTier(ab, tier);
            if (reqLevel > 0 && currentLevel < reqLevel)
            {
                failReason = $"requires {ownerSkill.SkillName} Lv{reqLevel}";
                return false;
            }

            object reqsObj = ab.AbilityDef != null
                ? (GetObjectMember(ab.AbilityDef, "Requirements") ?? GetObjectMember(ab.AbilityDef, "requirements"))
                : null;

            if (reqsObj is IEnumerable reqs)
            {
                foreach (object req in reqs)
                {
                    if (req == null) continue;
                    Type reqType = req.GetType();

                    int reqAppliesFromTier = GetIntMember(req, "MinimumTier", 0);
                    if (reqAppliesFromTier > 0 && tier < reqAppliesFromTier)
                    {
                        continue;
                    }

                    bool? fulfilled = TryEvaluateRequirementIsFulfilled(req, reqType, ab.PlayerAbility, skillSet, tier);
                    if (fulfilled.HasValue)
                    {
                        if (!fulfilled.Value)
                        {
                            failReason = DescribeRequirementFailure(req, reqType);
                            return false;
                        }
                        continue;
                    }

                    if (!EvaluateRequirementByProperties(req, reqType, allSkills, out string propFail))
                    {
                        failReason = propFail;
                        return false;
                    }
                }
            }

            if (reqsObj == null && ab.PlayerAbility != null)
            {
                Type paType = ab.PlayerAbility.GetType();
                MethodInfo rfInt = paType.GetMethod("RequirementsFulfilled", AllInstance, null, new[] { typeof(int) }, null);
                if (rfInt != null && rfInt.ReturnType == typeof(bool))
                {
                    try
                    {
                        if (!(bool)rfInt.Invoke(ab.PlayerAbility, new object[] { tier }))
                        {
                            failReason = "requirements not met";
                            return false;
                        }
                    }
                    catch { }
                }
            }

            return true;
        }

        private static bool? TryEvaluateRequirementIsFulfilled(
            object req,
            Type reqType,
            object playerAbility,
            object skillSet,
            int tier)
        {
            foreach (MethodInfo m in reqType.GetMethods(AllInstance))
            {
                if (m.ReturnType != typeof(bool)) continue;
                if (!m.Name.Contains("Fulfilled", StringComparison.OrdinalIgnoreCase) &&
                    !m.Name.Contains("Satisfied", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var ps = m.GetParameters();
                try
                {
                    if (ps.Length == 2 && ps[0].ParameterType.IsInstanceOfType(playerAbility) && ps[1].ParameterType == typeof(int))
                    {
                        return (bool)m.Invoke(req, new object[] { playerAbility, tier });
                    }
                    if (ps.Length == 1 && ps[0].ParameterType.IsInstanceOfType(playerAbility))
                    {
                        return (bool)m.Invoke(req, new object[] { playerAbility });
                    }
                    if (ps.Length == 2 && ps[0].ParameterType.IsInstanceOfType(skillSet) && ps[1].ParameterType == typeof(int))
                    {
                        return (bool)m.Invoke(req, new object[] { skillSet, tier });
                    }
                    if (ps.Length == 1 && ps[0].ParameterType.IsInstanceOfType(skillSet))
                    {
                        return (bool)m.Invoke(req, new object[] { skillSet });
                    }
                }
                catch { }
            }

            return null;
        }

        private static bool EvaluateRequirementByProperties(
            object req,
            Type reqType,
            List<SkillContext> allSkills,
            out string failReason)
        {
            failReason = "";
            string typeName = reqType.Name;

            if (typeName.Contains("Ability", StringComparison.OrdinalIgnoreCase))
            {
                object reqAbObj = GetObjectMember(req, "Ability");
                int reqAbId = reqAbObj != null ? GetIntMember(reqAbObj, "Id", -1) : GetIntMember(req, "AbilityId", -1);
                string reqAbName = reqAbObj != null ? (GetStringMember(reqAbObj, "Name") ?? "") : (GetStringMember(req, "AbilityName") ?? "");
                int reqTier = GetIntMember(req, "RequiredTier", GetIntMember(req, "Tier", 1));
                bool isExclusive = typeName.Contains("Exclusive", StringComparison.OrdinalIgnoreCase);

                foreach (var sc in allSkills)
                {
                    foreach (var a in sc.Abilities)
                    {
                        bool match = (reqAbId >= 0 && a.AbilityId == reqAbId) ||
                                     (!string.IsNullOrEmpty(reqAbName) && string.Equals(a.Name, reqAbName, StringComparison.OrdinalIgnoreCase));
                        if (!match) continue;

                        if (isExclusive)
                        {
                            if (a.Tier > 0)
                            {
                                failReason = $"exclusive with {a.Name}";
                                return false;
                            }
                        }
                        else if (a.Tier < reqTier)
                        {
                            failReason = $"requires {a.Name} T{reqTier}";
                            return false;
                        }
                    }
                }
            }

            if (typeName.Contains("Skill", StringComparison.OrdinalIgnoreCase))
            {
                object reqSkObj = GetObjectMember(req, "Skill");
                int reqSkId = reqSkObj != null ? GetIntMember(reqSkObj, "Id", -1) : GetIntMember(req, "SkillId", -1);
                string reqSkName = reqSkObj != null ? (GetStringMember(reqSkObj, "Name") ?? "") : (GetStringMember(req, "SkillName") ?? "");
                int reqLv = GetIntMember(req, "MinimumLevel", GetIntMember(req, "RequiredLevel", GetIntMember(req, "Level", 0)));

                if (reqLv > 0)
                {
                    foreach (var sc in allSkills)
                    {
                        bool match = (reqSkId >= 0 && sc.SkillId == reqSkId) ||
                                     (!string.IsNullOrEmpty(reqSkName) && string.Equals(sc.SkillName, reqSkName, StringComparison.OrdinalIgnoreCase));
                        if (!match) continue;

                        int curLv = GetIntMember(sc.PlayerSkill, "Level", sc.NewLevel);
                        if (curLv < reqLv)
                        {
                            failReason = $"requires {sc.SkillName} Lv{reqLv}";
                            return false;
                        }
                    }
                }
            }

            return true;
        }

        private static string DescribeRequirementFailure(object req, Type reqType)
        {
            string n = reqType.Name;
            if (n.Contains("Ability", StringComparison.OrdinalIgnoreCase)) return "prereq perk lost";
            if (n.Contains("Skill", StringComparison.OrdinalIgnoreCase)) return "skill lvl req";
            if (n.Contains("Class", StringComparison.OrdinalIgnoreCase)) return "class req";
            if (n.Contains("Trait", StringComparison.OrdinalIgnoreCase)) return "trait req";
            return $"req ({n})";
        }

        private static int GetRequiredLevelForTier(AbilityContext ab, int tier)
        {
            if (tier <= 0) return 0;

            if (ab.AbilityDef != null)
            {
                MethodInfo m = ab.AbilityDef.GetType().GetMethod("RequiredLevel", AllInstance, null, new[] { typeof(int) }, null);
                if (m != null && (m.ReturnType == typeof(int) || m.ReturnType == typeof(float)))
                {
                    try
                    {
                        return Convert.ToInt32(m.Invoke(ab.AbilityDef, new object[] { tier }));
                    }
                    catch { }
                }
            }

            if (ab.MinLevel <= 0 && ab.LevelPerTier <= 0) return 0;
            return ab.MinLevel + Math.Max(0, tier - 1) * Math.Max(0, ab.LevelPerTier);
        }

        // ======================================================================
        // Direct Safe Mutation Helpers (Zero Unwanted Side Effects)
        // ======================================================================

        private static void ApplyLevelAndExpDirect(object pSkill, Type pSkillType, int level, float exp, float reqExp)
        {
            // Write backing fields directly so PlayerSkill.Level / Experience setters cannot auto-level
            // back up or corrupt AbilityPoints while we are finalizing state.
            FieldInfo lvField = pSkillType.GetField("level", AllInstance);
            if (lvField != null && lvField.FieldType == typeof(int))
            {
                lvField.SetValue(pSkill, level);
            }
            else
            {
                SetIntMember(pSkill, "Level", level);
            }

            if (reqExp > 0f)
            {
                SetFloatMember(pSkill, "RequiredExperience", reqExp);
            }

            FieldInfo expField = pSkillType.GetField("experience", AllInstance);
            if (expField != null && expField.FieldType == typeof(float))
            {
                expField.SetValue(pSkill, exp);
            }
            else
            {
                SetFloatMember(pSkill, "Experience", exp);
            }
        }

        private static void SetAbilityTierWithCallback(AbilityContext ab, int newTier)
        {
            int oldTier = GetIntMember(ab.PlayerAbility, "Tier", ab.Tier);

            // Write backing field directly so xLib's unlearn-cost/cooldown rules cannot block the drop,
            // then fire Ability.OnTierChanged so stat perks (Strong Back, Long Life, etc.) update cleanly!
            FieldInfo tierField = ab.PlayerAbility.GetType().GetField("tier", AllInstance);
            if (tierField != null && tierField.FieldType == typeof(int))
            {
                tierField.SetValue(ab.PlayerAbility, newTier);
                FireAbilityOnTierChanged(ab.AbilityDef, ab.PlayerAbility, oldTier);
                return;
            }

            MethodInfo setTier = ab.PlayerAbility.GetType().GetMethod("SetTier", AllInstance, null, new[] { typeof(int) }, null);
            if (setTier != null)
            {
                try
                {
                    setTier.Invoke(ab.PlayerAbility, new object[] { newTier });
                    return;
                }
                catch { }
            }

            SetIntMember(ab.PlayerAbility, "Tier", newTier);
        }

        private static void SetClientAbilityTierDirect(object playerAbility, object abilityDef, int oldTier, int newTier)
        {
            FieldInfo tierField = playerAbility.GetType().GetField("tier", AllInstance);
            if (tierField != null && tierField.FieldType == typeof(int))
            {
                tierField.SetValue(playerAbility, newTier);
                FireAbilityOnTierChanged(abilityDef, playerAbility, oldTier);
                return;
            }
            SetIntMember(playerAbility, "Tier", newTier);
        }

        private static void FireAbilityOnTierChanged(object abilityDef, object playerAbility, int oldTier)
        {
            if (abilityDef == null || playerAbility == null) return;
            try
            {
                MethodInfo onChanged = abilityDef.GetType().GetMethod(
                    "OnTierChanged",
                    AllInstance,
                    null,
                    new[] { playerAbility.GetType(), typeof(int) },
                    null
                );
                onChanged?.Invoke(abilityDef, new object[] { playerAbility, oldTier });
            }
            catch { }
        }

        private static List<AbilityContext> CollectAllAbilities(SkillContext owner)
        {
            var list = new List<AbilityContext>();
            object raw = GetObjectMember(owner.PlayerSkill, "PlayerAbilities")
                      ?? GetObjectMember(owner.PlayerSkill, "playerAbilities");
            if (raw is not IEnumerable enumerable) return list;

            foreach (object pa in enumerable)
            {
                if (pa == null) continue;
                int tier = GetIntMember(pa, "Tier", 0);
                object abDef = GetObjectMember(pa, "Ability");
                int abId = abDef != null ? GetIntMember(abDef, "Id", -1) : GetIntMember(pa, "Id", -1);
                string abName = abDef != null
                    ? (GetStringMember(abDef, "DisplayName") ?? GetStringMember(abDef, "Name") ?? $"Ability#{abId}")
                    : $"Ability#{abId}";

                int minLv = abDef != null ? GetIntMember(abDef, "MinLevel", 0) : 0;
                int lvPerTier = abDef != null
                    ? GetIntMember(abDef, "RequiredLevelPerTier", GetIntMember(abDef, "MinLevelPerTier", GetIntMember(abDef, "LevelPerTier", 0)))
                    : 0;

                list.Add(new AbilityContext
                {
                    OwnerSkill = owner,
                    PlayerAbility = pa,
                    AbilityDef = abDef,
                    AbilityId = abId,
                    Name = abName,
                    OldTier = tier,
                    Tier = tier,
                    MinLevel = minLv,
                    LevelPerTier = lvPerTier
                });
            }

            return list;
        }

        // ======================================================================
        // General xLib Reflection Utilities
        // ======================================================================

        private static object FindXLevelingModSystem(ICoreAPI api)
        {
            object xLeveling = api.ModLoader.GetModSystem("XLib.XLeveling.XLeveling");
            if (xLeveling != null) return xLeveling;

            foreach (var sys in api.ModLoader.Systems)
            {
                if (sys == null) continue;
                string fullName = sys.GetType().FullName ?? "";
                if (fullName.EndsWith(".XLeveling", StringComparison.Ordinal) ||
                    string.Equals(sys.GetType().Name, "XLeveling", StringComparison.Ordinal))
                {
                    return sys;
                }
            }
            return null;
        }

        private static object GetLevelingApi(object xLeveling)
        {
            if (xLeveling == null) return null;
            foreach (string name in new[] { "IXLevelingAPI", "Server", "XLevelingServer", "XLevelingClient", "Api" })
            {
                object val = GetObjectMember(xLeveling, name);
                if (val != null) return val;
            }
            return null;
        }

        private static object FindPlayerSkillSetServer(IServerPlayer player, object serverApi)
        {
            if (serverApi != null)
            {
                Type st = serverApi.GetType();
                MethodInfo getByPlayer = st.GetMethod("GetPlayerSkillSet", AllInstance, null, new[] { typeof(IPlayer) }, null)
                                      ?? st.GetMethod("GetPlayerSkillSet", AllInstance, null, new[] { typeof(IServerPlayer) }, null);
                if (getByPlayer != null)
                {
                    object res = getByPlayer.Invoke(serverApi, new object[] { player });
                    if (res != null) return res;
                }
            }

            foreach (EntityBehavior beh in player.Entity.SidedProperties.Behaviors)
            {
                if (beh != null && (beh.GetType().FullName == "XLib.XLeveling.PlayerSkillSet" || beh.GetType().Name == "PlayerSkillSet"))
                {
                    return beh;
                }
            }

            return null;
        }

        private static List<object> GetPlayerSkillsList(object skillSet)
        {
            var result = new List<object>();
            object raw = GetObjectMember(skillSet, "PlayerSkills") ?? GetObjectMember(skillSet, "playerSkills");
            if (raw is IEnumerable enumerable)
            {
                foreach (object item in enumerable)
                {
                    if (item != null) result.Add(item);
                }
            }
            return result;
        }

        private static IServerNetworkChannel FindServerChannel(object obj)
        {
            if (obj == null) return null;
            Type t = obj.GetType();

            foreach (FieldInfo f in t.GetFields(AllInstance))
            {
                if (typeof(IServerNetworkChannel).IsAssignableFrom(f.FieldType))
                {
                    if (f.GetValue(obj) is IServerNetworkChannel ch) return ch;
                }
            }

            foreach (PropertyInfo p in t.GetProperties(AllInstance))
            {
                if (p.GetIndexParameters().Length != 0) continue;
                if (typeof(IServerNetworkChannel).IsAssignableFrom(p.PropertyType))
                {
                    if (p.GetValue(obj) is IServerNetworkChannel ch) return ch;
                }
            }

            return null;
        }

        private static int GetSkillMinLevel(object skillDef, int fallback)
        {
            int ml = GetIntMember(skillDef, "MinLevel", int.MinValue);
            return ml != int.MinValue ? ml : fallback;
        }

        private static string GetSkillDisplayName(object skillDef)
        {
            return GetStringMember(skillDef, "Name")
                ?? GetStringMember(skillDef, "DisplayName")
                ?? "skill";
        }

        private static object GetObjectMember(object obj, string name)
        {
            if (obj == null) return null;
            Type t = obj.GetType();
            PropertyInfo p = t.GetProperty(name, AllInstance);
            if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(obj);
            FieldInfo f = t.GetField(name, AllInstance);
            return f?.GetValue(obj);
        }

        private static string GetStringMember(object obj, string name)
        {
            return GetObjectMember(obj, name)?.ToString();
        }

        private static int GetIntMember(object obj, string name, int defaultVal)
        {
            object v = GetObjectMember(obj, name);
            if (v == null) return defaultVal;
            try { return Convert.ToInt32(v); } catch { return defaultVal; }
        }

        private static float GetFloatMember(object obj, string name, float defaultVal)
        {
            object v = GetObjectMember(obj, name);
            if (v == null) return defaultVal;
            try { return Convert.ToSingle(v); } catch { return defaultVal; }
        }

        private static void SetIntMember(object obj, string name, int value)
        {
            if (obj == null) return;
            Type t = obj.GetType();
            PropertyInfo p = t.GetProperty(name, AllInstance);
            MethodInfo setter = p?.GetSetMethod(nonPublic: true);
            if (setter != null)
            {
                setter.Invoke(obj, new object[] { value });
                return;
            }

            string lower = char.ToLowerInvariant(name[0]) + name.Substring(1);
            foreach (string fName in new[] { name, lower, "_" + lower, $"<{name}>k__BackingField" })
            {
                FieldInfo f = t.GetField(fName, AllInstance);
                if (f != null && f.FieldType == typeof(int))
                {
                    f.SetValue(obj, value);
                    return;
                }
            }
        }

        private static void SetFloatMember(object obj, string name, float value)
        {
            if (obj == null) return;
            Type t = obj.GetType();
            PropertyInfo p = t.GetProperty(name, AllInstance);
            MethodInfo setter = p?.GetSetMethod(nonPublic: true);
            if (setter != null)
            {
                setter.Invoke(obj, new object[] { value });
                return;
            }

            string lower = char.ToLowerInvariant(name[0]) + name.Substring(1);
            foreach (string fName in new[] { name, lower, "_" + lower, $"<{name}>k__BackingField" })
            {
                FieldInfo f = t.GetField(fName, AllInstance);
                if (f != null && (f.FieldType == typeof(float) || f.FieldType == typeof(double)))
                {
                    f.SetValue(obj, f.FieldType == typeof(double) ? (object)(double)value : value);
                    return;
                }
            }
        }
    }
}