using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using TerrariaApi.Server;
using TShockAPI;

namespace SentrySynergyPlugin
{
    [ApiVersion(2, 1)]
    public class SentrySynergy : TerrariaPlugin
    {
        public override string Name => "SentrySynergy";
        public override string Author => "Custom";
        public override Version Version => new Version(5, 0, 0);
        public override string Description => "Lightning link between nearby sentries (fire rate and homing optional).";

        // ===== PENGATURAN =====
        private const float BaseRangeBlocks = 40f;     // jarak link awal (blok)
        private const float RangeGrowth = 1.5f;        // jarak x1.5 per tetangga
        private const int EffectDurationTicks = 120;   // petir tampil 2 detik sejak sentry masuk area
        private const int LinkEveryTicks = 6;          // seberapa sering petir digambar ulang
        private const int VisualLifeTicks = 8;         // umur tiap titik petir
        private const float LinkSpacing = 45f;         // jarak antar titik (besar = petir lebih tipis)
        private const int MaxLinkPoints = 20;          // batas titik per link

        // Fire rate (salinan tembakan) dan homing. Ubah ke false untuk mematikan.
        private const bool EnableLightning = false;   // efek petir antar sentry (dimatikan)
        private const bool EnableFireRate = true;
        private const bool EnableHoming = true;
        private const float SpeedPerNeighbor = 2f;
        private const int MaxSpeedMultiplier = 8;
        private const int HomingGroupSize = 5;
        private const float HomingRange = 600f;
        private const float HomingStrength = 0.15f;
        private const float ShotDetectRadius = 120f;
        private const int MaxShotInterval = 240;
        private const int MaxPending = 120;
        private const int CopyLifeTicks = 120;           // salinan tembakan hilang setelah 2 detik (juga yang piercing)
        private const int MaxLiveCopies = 60;            // batas salinan yang hidup bersamaan, biar tidak lag
        private const float FireRateBonusScale = 0.5f;   // bonus fire rate dikali ini (0.5 = bonusnya setengah)
        private const float EnemyPriorityRange = 900f;   // ada musuh sedekat ini = sentry tidak diarahkan ke dummy
        private const float DummyRange = 800f;           // jangkauan sentry ke target dummy
        private const int DefaultShotInterval = 60;      // jeda tembak awal (tick) sebelum terukur

        // Proyektil visual petir (435 = MartianTurretBolt). Ganti saat server jalan: /sentrydebug bolt <id>
        private int visualType = ProjectileID.MartianTurretBolt;

        private class PendingShot
        {
            public int DueTick;
            public int SentrySlot;
            public Vector2 Offset;
            public Vector2 Velocity;
            public int Type;
            public int Damage;
            public float Knockback;
            public int Owner;
            public float Ai0;
            public float Ai1;
            public bool Homing;
        }

        // Titik petir dihapus manual dari server DAN semua client (client tidak tahu umur 8 tick dari server)
        private class VisualEntry
        {
            public int Slot;
            public int Owner;
            public int Ident;
            public int DieTick;
            public int Type;
            public bool IsCopy;
        }
        private int liveCopies;

        private static readonly System.Reflection.FieldInfo IdentityField = typeof(Projectile).GetField("identity");
        private readonly List<VisualEntry> visuals = new List<VisualEntry>();

        private int tick;
        private readonly Dictionary<int, int> linkStart = new Dictionary<int, int>();
        private readonly HashSet<int> currentLinks = new HashSet<int>();

        private readonly bool[] homing = new bool[Main.maxProjectiles];
        private readonly bool[] seen = new bool[Main.maxProjectiles];
        private readonly int[] lastTimeLeft = new int[Main.maxProjectiles];
        private readonly int[] lastShot = new int[Main.maxProjectiles];
        private readonly int[] lastInterval = new int[Main.maxProjectiles];
        private readonly List<PendingShot> pending = new List<PendingShot>();

        // Contoh tembakan tiap jenis sentry (dipelajari dari tembakan asli), dipakai untuk menembak target dummy
        private class ShotTemplate
        {
            public int Type;
            public int Damage;
            public float Knockback;
            public float Speed;
            public float Ai0;
            public float Ai1;
            public Vector2 Offset;
            public int Interval = DefaultShotInterval;
        }
        private readonly Dictionary<int, ShotTemplate> templates = new Dictionary<int, ShotTemplate>();
        private readonly int[] nextDummyShot = new int[Main.maxProjectiles];
        private readonly float[] shotAcc = new float[Main.maxProjectiles];

        private readonly int[] dbgSentries = new int[Main.maxPlayers];
        private readonly int[] dbgLinks = new int[Main.maxPlayers];
        private readonly int[] dbgMaxNeighbors = new int[Main.maxPlayers];
        private readonly int[] dbgMaxGroup = new int[Main.maxPlayers];
        private int shotsDetected, copiesSpawned, visualSpawned, visualFailed, linkBursts, spawnNoSlot;

        public SentrySynergy(Main game) : base(game) { }

        public override void Initialize()
        {
            ServerApi.Hooks.GameUpdate.Register(this, OnGameUpdate);
            Commands.ChatCommands.Add(new Command(OnDebug, "sentrydebug"));
            Console.WriteLine("[SentrySynergy] v" + Version + " loaded");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ServerApi.Hooks.GameUpdate.Deregister(this, OnGameUpdate);
                Commands.ChatCommands.RemoveAll(c => c.CommandDelegate == OnDebug);
            }
            base.Dispose(disposing);
        }

        private void OnDebug(CommandArgs e)
        {
            if (e.Parameters.Count >= 2 && e.Parameters[0] == "bolt")
            {
                int id;
                bool ok = int.TryParse(e.Parameters[1], out id);
                if (!ok)
                {
                    // Bisa juga pakai nama, mis. /sentrydebug bolt VortexLightning
                    System.Reflection.FieldInfo f = typeof(ProjectileID).GetField(e.Parameters[1],
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    if (f != null && f.IsLiteral)
                    {
                        id = Convert.ToInt32(f.GetRawConstantValue());
                        ok = true;
                    }
                }

                if (ok)
                {
                    visualType = id;
                    e.Player.SendSuccessMessage("Proyektil petir diganti ke ID " + id);
                }
                else
                {
                    e.Player.SendErrorMessage("ID atau nama proyektil tidak dikenal: " + e.Parameters[1]);
                }
                return;
            }

            int i = e.Player.Index;
            e.Player.SendInfoMessage("[SentrySynergy] sentry kamu: " + dbgSentries[i]
                + ", link: " + dbgLinks[i]
                + ", tetangga terbanyak: " + dbgMaxNeighbors[i]
                + ", grup terbesar: " + dbgMaxGroup[i]);
            e.Player.SendInfoMessage("Petir (ID " + visualType + ") berhasil: " + visualSpawned
                + ", gagal: " + visualFailed + ", kali link baru: " + linkBursts
                + ", slot penuh: " + spawnNoSlot + ". Ganti ID: /sentrydebug bolt <id>");
        }

        private void OnGameUpdate(EventArgs args)
        {
            tick++;
            currentLinks.Clear();

            for (int p = 0; p < Main.maxProjectiles; p++)
            {
                if (!Main.projectile[p].active)
                {
                    seen[p] = false;
                    homing[p] = false;
                    lastShot[p] = 0;
                    lastInterval[p] = 0;
                    shotAcc[p] = 0f;
                    nextDummyShot[p] = 0;
                }
            }

            ProcessVisuals();
            if (EnableFireRate) ProcessPending();

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                dbgSentries[i] = 0;
                dbgLinks[i] = 0;
                dbgMaxNeighbors[i] = 0;
                dbgMaxGroup[i] = 0;

                Player player = Main.player[i];
                if (!player.active || player.dead) continue;

                List<Projectile> sentries = new List<Projectile>();
                for (int p = 0; p < Main.maxProjectiles; p++)
                {
                    Projectile proj = Main.projectile[p];
                    if (proj.active && proj.owner == i && proj.sentry)
                        sentries.Add(proj);
                }

                int n = sentries.Count;
                int[] neighbors = new int[n];
                int[] groupSize = new int[n];

                if (n > 0)
                {
                    float baseRange = BaseRangeBlocks * 16f;

                    // Radius tiap sentry: x1.5 untuk setiap tetangga yang terjangkau
                    float[] radius = new float[n];
                    for (int a = 0; a < n; a++)
                    {
                        List<float> dists = new List<float>();
                        for (int b = 0; b < n; b++)
                        {
                            if (a != b)
                                dists.Add(Vector2.Distance(sentries[a].Center, sentries[b].Center));
                        }
                        dists.Sort();

                        int count = 0;
                        foreach (float d in dists)
                        {
                            if (d <= baseRange * (float)Math.Pow(RangeGrowth, count)) count++;
                            else break;
                        }
                        radius[a] = baseRange * (float)Math.Pow(RangeGrowth, count);
                    }

                    int[] parent = new int[n];
                    for (int a = 0; a < n; a++) parent[a] = a;

                    int links = 0;
                    for (int a = 0; a < n; a++)
                    {
                        for (int b = a + 1; b < n; b++)
                        {
                            float dist = Vector2.Distance(sentries[a].Center, sentries[b].Center);
                            if (dist > Math.Max(radius[a], radius[b])) continue;

                            links++;
                            neighbors[a]++;
                            neighbors[b]++;

                            int ra = Find(parent, a);
                            int rb = Find(parent, b);
                            if (ra != rb) parent[ra] = rb;

                            // Petir hanya muncul saat link baru terbentuk, lalu hilang setelah 2 detik
                            int sa = sentries[a].whoAmI;
                            int sb = sentries[b].whoAmI;
                            int key = Math.Min(sa, sb) * 1000 + Math.Max(sa, sb);
                            currentLinks.Add(key);

                            if (!linkStart.ContainsKey(key))
                            {
                                linkStart[key] = tick;
                                linkBursts++;
                            }

                            int age = tick - linkStart[key];
                            if (EnableLightning && age < EffectDurationTicks && tick % LinkEveryTicks == 0)
                                DrawElectricLink(sentries[a].Center, sentries[b].Center, i);
                        }
                    }

                    int[] rootCount = new int[n];
                    for (int a = 0; a < n; a++) rootCount[Find(parent, a)]++;
                    for (int a = 0; a < n; a++) groupSize[a] = rootCount[Find(parent, a)];

                    dbgSentries[i] = n;
                    dbgLinks[i] = links;
                    for (int a = 0; a < n; a++)
                    {
                        if (neighbors[a] > dbgMaxNeighbors[i]) dbgMaxNeighbors[i] = neighbors[a];
                        if (groupSize[a] > dbgMaxGroup[i]) dbgMaxGroup[i] = groupSize[a];
                    }
                }

                if (EnableFireRate || EnableHoming)
                    ProcessProjectiles(i, sentries, groupSize, neighbors);

                if (EnableFireRate && n > 0)
                    ProcessDummyTargets(sentries, neighbors);
            }

            // Link yang sudah putus dilupakan, supaya kalau masuk area lagi petirnya muncul lagi
            List<int> stale = null;
            foreach (int key in linkStart.Keys)
            {
                if (!currentLinks.Contains(key))
                {
                    if (stale == null) stale = new List<int>();
                    stale.Add(key);
                }
            }
            if (stale != null)
            {
                foreach (int key in stale) linkStart.Remove(key);
            }
        }

        // ---------- Petir ----------
        private void DrawElectricLink(Vector2 posA, Vector2 posB, int owner)
        {
            float distance = Vector2.Distance(posA, posB);
            int steps = Math.Min(MaxLinkPoints, Math.Max(2, (int)(distance / LinkSpacing)));

            for (int s = 0; s <= steps; s++)
            {
                float t = s / (float)steps;
                Vector2 pos = Vector2.Lerp(posA, posB, t);
                if (s != 0 && s != steps)
                {
                    pos.X += Main.rand.Next(-2, 3);
                    pos.Y += Main.rand.Next(-2, 3);
                }

                int idx = SpawnProjectile(pos, Vector2.Zero, visualType, 0, 0f, owner, 0f, 0f, true);
                if (idx >= 0) visualSpawned++;
                else visualFailed++;
            }
        }

        // Beri identitas unik (supaya client tidak menyamakan proyektil) dan jadwalkan penghapusan
        private void RegisterTimed(Projectile np, int slot, int owner, int lifeTicks, bool isCopy)
        {
            int ident = slot;
            if (IdentityField != null)
            {
                ident = 30000 + slot;
                IdentityField.SetValue(np, Convert.ChangeType(ident, IdentityField.FieldType));
            }
            visuals.Add(new VisualEntry
            {
                Slot = slot,
                Owner = owner,
                Ident = ident,
                DieTick = tick + lifeTicks,
                Type = np.type,
                IsCopy = isCopy
            });
            if (isCopy) liveCopies++;
        }

        private void ProcessVisuals()
        {
            for (int k = visuals.Count - 1; k >= 0; k--)
            {
                VisualEntry v = visuals[k];
                if (tick < v.DieTick) continue;
                visuals.RemoveAt(k);
                if (v.IsCopy) liveCopies--;

                // Pastikan slot masih berisi proyektil yang sama (bukan yang lain di slot yang dipakai ulang)
                Projectile pr = Main.projectile[v.Slot];
                if (!pr.active || pr.owner != v.Owner || pr.type != v.Type) continue;

                // 29 = KillProjectile: hapus di semua client, lalu di server
                NetMessage.SendData(29, -1, -1, null, v.Ident, v.Owner);
                pr.active = false;
            }
        }

        // Spawn manual (Projectile.NewProjectile ditolak server untuk proyektil milik pemain)
        private int SpawnProjectile(Vector2 center, Vector2 velocity, int type, int damage, float knockback,
            int owner, float ai0, float ai1, bool visualOnly)
        {
            int slot = -1;
            for (int j = 0; j < Main.maxProjectiles; j++)
            {
                if (!Main.projectile[j].active) { slot = j; break; }
            }
            if (slot < 0) { spawnNoSlot++; return -1; }
            if (!visualOnly && liveCopies >= MaxLiveCopies) return -1;

            Projectile np = Main.projectile[slot];
            np.SetDefaults(type);
            np.position = new Vector2(center.X - np.width * 0.5f, center.Y - np.height * 0.5f);
            np.velocity = velocity;
            np.damage = damage;
            np.knockBack = knockback;
            np.owner = owner;
            np.ai[0] = ai0;
            np.ai[1] = ai1;
            np.active = true;

            if (visualOnly)
            {
                np.friendly = false;
                np.hostile = false;
                np.damage = 0;
                np.timeLeft = VisualLifeTicks + 30; // cadangan; penghapusan utama lewat ProcessVisuals
                seen[slot] = true;
                lastTimeLeft[slot] = np.timeLeft;

                RegisterTimed(np, slot, owner, VisualLifeTicks, false);
            }
            else
            {
                // Salinan tembakan: server yang menghapusnya setelah CopyLifeTicks (client tidak tahu umurnya)
                np.timeLeft = Math.Min(np.timeLeft, CopyLifeTicks + 30);
                RegisterTimed(np, slot, owner, CopyLifeTicks, true);
            }

            NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, slot);
            return slot;
        }

        private static int Find(int[] parent, int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        // ---------- Fitur lama (fire rate + homing), aktif hanya jika flag di atas true ----------
        private void ProcessProjectiles(int owner, List<Projectile> sentries, int[] groupSize, int[] neighbors)
        {
            for (int p = 0; p < Main.maxProjectiles; p++)
            {
                Projectile proj = Main.projectile[p];
                if (!proj.active || proj.owner != owner || proj.sentry) continue;

                bool isNew = !seen[p] || proj.timeLeft > lastTimeLeft[p];
                seen[p] = true;
                lastTimeLeft[p] = proj.timeLeft;

                if (isNew)
                {
                    homing[p] = false;

                    if (sentries.Count > 0 && proj.friendly && proj.damage > 0 && !proj.minion &&
                        proj.velocity.Length() >= 0.5f && !IsPlayersOwnShot(proj))
                    {
                        int near = -1;
                        float best = ShotDetectRadius;
                        for (int a = 0; a < sentries.Count; a++)
                        {
                            float d = Vector2.Distance(proj.Center, sentries[a].Center);
                            if (d < best) { best = d; near = a; }
                        }

                        if (near >= 0)
                        {
                            shotsDetected++;
                            homing[p] = EnableHoming && groupSize[near] >= HomingGroupSize;
                            if (EnableFireRate)
                                RegisterShot(sentries[near], proj, neighbors[near], homing[p]);
                        }
                    }
                }

                if (!homing[p]) continue;

                float speed = proj.velocity.Length();
                if (speed < 0.5f) continue;

                NPC target = FindClosestNPC(proj.Center, HomingRange);
                if (target == null) continue;

                Vector2 direction = Vector2.Normalize(target.Center - proj.Center);
                proj.velocity = Vector2.Lerp(proj.velocity, direction * speed, HomingStrength);

                if (tick % 3 == 0)
                    NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, p);
            }
        }

        private static bool IsPlayersOwnShot(Projectile proj)
        {
            Player pl = Main.player[proj.owner];
            return pl.itemAnimation > 0 && Vector2.Distance(proj.Center, pl.Center) < 100f;
        }

        private void RegisterShot(Projectile sentry, Projectile shot, int neighborCount, bool isHoming)
        {
            int slot = sentry.whoAmI;

            int interval;
            if (lastShot[slot] == tick)
            {
                interval = lastInterval[slot];
            }
            else
            {
                interval = lastShot[slot] == 0 ? 0 : tick - lastShot[slot];
                lastShot[slot] = tick;
                lastInterval[slot] = interval;
            }

            // Pelajari contoh tembakan jenis sentry ini (dipakai untuk target dummy)
            ShotTemplate tpl;
            if (!templates.TryGetValue(sentry.type, out tpl))
            {
                tpl = new ShotTemplate();
                templates[sentry.type] = tpl;
            }
            tpl.Type = shot.type;
            tpl.Damage = shot.damage;
            tpl.Knockback = shot.knockBack;
            tpl.Speed = shot.velocity.Length();
            tpl.Ai0 = shot.ai[0];
            tpl.Ai1 = shot.ai[1];
            tpl.Offset = shot.Center - sentry.Center;
            if (interval >= 3 && interval <= MaxShotInterval) tpl.Interval = interval;

            if (neighborCount <= 0) return;
            if (interval < 3 || interval > MaxShotInterval) return;

            // Bonus fire rate (sudah dikali FireRateBonusScale). Pecahan dikumpulkan supaya tetap akurat.
            shotAcc[slot] += ExtraRate(neighborCount);
            int copies = (int)shotAcc[slot];
            shotAcc[slot] -= copies;

            for (int k = 1; k <= copies; k++)
            {
                if (pending.Count >= MaxPending) return;

                int delay = Math.Max(1, (int)Math.Round(interval * k / (float)(copies + 1)));
                pending.Add(new PendingShot
                {
                    DueTick = tick + delay,
                    SentrySlot = slot,
                    Offset = shot.Center - sentry.Center,
                    Velocity = shot.velocity,
                    Type = shot.type,
                    Damage = shot.damage,
                    Knockback = shot.knockBack,
                    Owner = shot.owner,
                    Ai0 = shot.ai[0],
                    Ai1 = shot.ai[1],
                    Homing = isHoming
                });
            }
        }

        private void ProcessPending()
        {
            for (int k = pending.Count - 1; k >= 0; k--)
            {
                PendingShot ps = pending[k];
                if (tick < ps.DueTick) continue;
                pending.RemoveAt(k);

                Projectile s = Main.projectile[ps.SentrySlot];
                if (!s.active || !s.sentry || s.owner != ps.Owner) continue;

                Vector2 pos = s.Center + ps.Offset;
                int idx = SpawnProjectile(pos, ps.Velocity, ps.Type, ps.Damage, ps.Knockback,
                    ps.Owner, ps.Ai0, ps.Ai1, false);

                if (idx >= 0)
                {
                    seen[idx] = true;
                    lastTimeLeft[idx] = Main.projectile[idx].timeLeft;
                    homing[idx] = ps.Homing;
                    copiesSpawned++;
                }
            }
        }

        // Tambahan tembakan per tembakan asli: 1 tetangga = 0.5, 2 = 1.5, 3 = 3.5 (batas pengali masih berlaku)
        private static float ExtraRate(int neighborCount)
        {
            float mult = Math.Min(MaxSpeedMultiplier, (float)Math.Pow(SpeedPerNeighbor, neighborCount));
            return (mult - 1f) * FireRateBonusScale;
        }

        // Sentry menembak target dummy kalau tidak ada musuh di sekitar. Musuh selalu diutamakan.
        private void ProcessDummyTargets(List<Projectile> sentries, int[] neighbors)
        {
            for (int a = 0; a < sentries.Count; a++)
            {
                Projectile s = sentries[a];
                int slot = s.whoAmI;

                ShotTemplate tpl;
                if (!templates.TryGetValue(s.type, out tpl) || tpl.Speed < 0.5f) continue;
                if (tick < nextDummyShot[slot]) continue;

                // Sentry baru menembak sendiri (misalnya ke musuh) -> jangan ganggu
                if (lastShot[slot] != 0 && tick - lastShot[slot] < tpl.Interval * 1.5f) continue;

                NPC dummy = null;
                bool enemyNear = false;
                float bestDummy = DummyRange * DummyRange;
                float enemySqr = EnemyPriorityRange * EnemyPriorityRange;

                for (int i = 0; i < Main.maxNPCs; i++)
                {
                    NPC npc = Main.npc[i];
                    if (!npc.active) continue;

                    float sqr = Vector2.DistanceSquared(s.Center, npc.Center);
                    if (npc.type == NPCID.TargetDummy)
                    {
                        if (sqr < bestDummy) { bestDummy = sqr; dummy = npc; }
                    }
                    else if (!npc.friendly && npc.lifeMax > 5 && !npc.dontTakeDamage && sqr < enemySqr)
                    {
                        enemyNear = true;
                        break;
                    }
                }

                if (enemyNear || dummy == null) continue;

                Vector2 from = s.Center + tpl.Offset;
                Vector2 dir = Vector2.Normalize(dummy.Center - from);
                int idx = SpawnProjectile(from, dir * tpl.Speed, tpl.Type, tpl.Damage, tpl.Knockback,
                    s.owner, tpl.Ai0, tpl.Ai1, false);

                if (idx >= 0)
                {
                    seen[idx] = true; // tandai supaya tidak dihitung sebagai tembakan sentry asli
                    lastTimeLeft[idx] = Main.projectile[idx].timeLeft;
                    copiesSpawned++;
                }

                nextDummyShot[slot] = tick + Math.Max(6, (int)(tpl.Interval / (1f + ExtraRate(neighbors[a]))));
            }
        }

        private NPC FindClosestNPC(Vector2 position, float maxRange)
        {
            NPC closest = null;
            float sqrRange = maxRange * maxRange;

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (npc.active && !npc.friendly && npc.lifeMax > 5 && !npc.dontTakeDamage)
                {
                    float sqr = Vector2.DistanceSquared(position, npc.Center);
                    if (sqr < sqrRange)
                    {
                        sqrRange = sqr;
                        closest = npc;
                    }
                }
            }
            return closest;
        }
    }
}
