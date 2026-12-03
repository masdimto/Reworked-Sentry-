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
        public override Version Version => new Version(3, 1, 0);
        public override string Description => "Sentry fire rate scaling, lightning link, and homing at 5+ linked sentries.";

        // ===== PENGATURAN (ubah di sini) =====
        private const float BaseRangeBlocks = 15f;     // jarak link awal (blok)
        private const float RangeGrowth = 1.5f;        // jarak x1.5 per tetangga
        private const float SpeedPerNeighbor = 2f;     // 1 tetangga = 2x, 2 = 4x, 3 = 8x, ...
        private const float MaxSpeedMultiplier = 8f;   // batas atas biar server tidak lag
        private const int HomingGroupSize = 5;         // jumlah sentry terhubung untuk homing
        private const float HomingRange = 600f;
        private const float HomingStrength = 0.15f;
        private const int LinkEveryTicks = 6;          // makin besar = petir makin tipis
        private const float LinkSpacing = 48f;         // jarak antar titik petir (pixel)
        private const int MaxLinkPoints = 10;          // batas titik per link
        // Proyektil visual (damage 0) untuk petir. Dust tidak ikut ter-sync dari server,
        // jadi petir digambar lewat proyektil kecil. Ganti ID ini kalau tampilannya kurang pas.
        private const int LinkVisualProjectile = ProjectileID.DD2LightningBugZap;

        // Source buatan sendiri (versi Terraria kamu butuh IEntitySource, tapi EntitySource_Misc tidak tersedia)
        private class SentrySource : Terraria.DataStructures.IEntitySource
        {
            public string Context => "SentrySynergy";
        }

        private int tick;
        private readonly float[] speedAccum = new float[Main.maxProjectiles];
        private readonly bool[] homing = new bool[Main.maxProjectiles];
        private readonly bool[] seen = new bool[Main.maxProjectiles];
        private readonly int[] lastTimeLeft = new int[Main.maxProjectiles];

        public SentrySynergy(Main game) : base(game) { }

        public override void Initialize()
        {
            ServerApi.Hooks.GameUpdate.Register(this, OnGameUpdate);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                ServerApi.Hooks.GameUpdate.Deregister(this, OnGameUpdate);
            base.Dispose(disposing);
        }

        private void OnGameUpdate(EventArgs args)
        {
            tick++;

            // Bersihkan data slot proyektil yang sudah tidak aktif
            for (int p = 0; p < Main.maxProjectiles; p++)
            {
                if (!Main.projectile[p].active)
                {
                    seen[p] = false;
                    homing[p] = false;
                    speedAccum[p] = 0f;
                }
            }

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player player = Main.player[i];
                if (!player.active || player.dead) continue;

                // 1. Kumpulkan sentry milik pemain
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

                    // 2. Radius tiap sentry: makin banyak tetangga terjangkau, makin jauh jangkauannya (x1.5 per tetangga)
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

                    // 3. Hubungkan sentry + hitung grup terhubung (union-find)
                    int[] parent = new int[n];
                    for (int a = 0; a < n; a++) parent[a] = a;

                    for (int a = 0; a < n; a++)
                    {
                        for (int b = a + 1; b < n; b++)
                        {
                            float dist = Vector2.Distance(sentries[a].Center, sentries[b].Center);
                            if (dist <= Math.Max(radius[a], radius[b]))
                            {
                                neighbors[a]++;
                                neighbors[b]++;

                                int ra = Find(parent, a);
                                int rb = Find(parent, b);
                                if (ra != rb) parent[ra] = rb;

                                if (tick % LinkEveryTicks == 0)
                                    DrawElectricLink(sentries[a].Center, sentries[b].Center, i);
                            }
                        }
                    }

                    int[] rootCount = new int[n];
                    for (int a = 0; a < n; a++) rootCount[Find(parent, a)]++;
                    for (int a = 0; a < n; a++) groupSize[a] = rootCount[Find(parent, a)];

                    // 4. Fire rate: jalankan AI sentry ekstra supaya tembakannya benar-benar lebih cepat
                    for (int a = 0; a < n; a++)
                    {
                        if (neighbors[a] <= 0) continue;

                        float mult = Math.Min(MaxSpeedMultiplier, (float)Math.Pow(SpeedPerNeighbor, neighbors[a]));
                        int slot = sentries[a].whoAmI;

                        speedAccum[slot] += mult - 1f;
                        int extraRuns = (int)speedAccum[slot];
                        speedAccum[slot] -= extraRuns;

                        for (int r = 0; r < extraRuns; r++)
                        {
                            if (!sentries[a].active) break;
                            sentries[a].AI();
                        }
                    }
                }

                // 5. Homing untuk proyektil yang keluar dari grup sentry >= 5
                ProcessProjectiles(i, sentries, groupSize);
            }
        }

        private void ProcessProjectiles(int owner, List<Projectile> sentries, int[] groupSize)
        {
            for (int p = 0; p < Main.maxProjectiles; p++)
            {
                Projectile proj = Main.projectile[p];
                if (!proj.active || proj.owner != owner || proj.sentry) continue;

                bool isNew = !seen[p] || proj.timeLeft > lastTimeLeft[p];
                seen[p] = true;
                lastTimeLeft[p] = proj.timeLeft;

                // Saat baru muncul: tandai kalau lahir dekat sentry dari grup yang cukup besar
                if (isNew)
                {
                    homing[p] = false;
                    if (proj.friendly && proj.damage > 0 && !proj.minion)
                    {
                        for (int a = 0; a < sentries.Count; a++)
                        {
                            if (groupSize[a] >= HomingGroupSize &&
                                Vector2.Distance(proj.Center, sentries[a].Center) < 100f)
                            {
                                homing[p] = true;
                                break;
                            }
                        }
                    }
                }

                if (!homing[p]) continue;

                float speed = proj.velocity.Length();
                if (speed < 0.5f) continue; // proyektil diam (mis. aura) dilewati

                NPC target = FindClosestNPC(proj.Center, HomingRange);
                if (target == null) continue;

                Vector2 direction = Vector2.Normalize(target.Center - proj.Center);
                proj.velocity = Vector2.Lerp(proj.velocity, direction * speed, HomingStrength);

                if (tick % 3 == 0)
                    NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, p);
            }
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

        private void DrawElectricLink(Vector2 posA, Vector2 posB, int owner)
        {
            float distance = Vector2.Distance(posA, posB);
            int steps = Math.Min(MaxLinkPoints, Math.Max(2, (int)(distance / LinkSpacing)));

            for (int s = 0; s <= steps; s++)
            {
                float t = s / (float)steps;
                Vector2 pos = Vector2.Lerp(posA, posB, t);
                pos.X += Main.rand.Next(-3, 4);
                pos.Y += Main.rand.Next(-3, 4);

                int idx = Projectile.NewProjectile(
                    new SentrySource(),
                    pos.X, pos.Y, 0f, 0f,
                    LinkVisualProjectile, 0, 0f, owner);

                if (idx >= 0 && idx < Main.maxProjectiles)
                {
                    Projectile v = Main.projectile[idx];
                    v.friendly = false;
                    v.hostile = false;
                    v.damage = 0;
                    v.timeLeft = 8;
                    NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, idx);
                }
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
