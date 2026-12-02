using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using TerrariaApi.Server;
using TShockAPI;

namespace SentrySynergyPlugin
{
    [ApiVersion(2, 1)]
    public class SentrySynergy : TerrariaPlugin
    {
        public override string Name => "SentrySynergy";
        public override string Author => "Custom";
        public override Version Version => new Version(1, 0, 0);
        public override string Description => "Sentry scaling speed, electric link, and homing at 5+ sentries.";

        public SentrySynergy(Main game) : base(game) { }

        public override void Initialize()
        {
            ServerApi.Hooks.GameUpdate.Register(this, OnGameUpdate);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ServerApi.Hooks.GameUpdate.Deregister(this, OnGameUpdate);
            }
            base.Dispose(disposing);
        }

        private void OnGameUpdate(EventArgs args)
        {
            // Jalankan logika untuk setiap pemain yang aktif
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player player = Main.player[i];
                if (!player.active || player.dead) continue;

                // 1. Kumpulkan semua sentry milik pemain ini
                List<Projectile> playerSentries = new List<Projectile>();
                for (int p = 0; p < Main.maxProjectiles; p++)
                {
                    Projectile proj = Main.projectile[p];
                    if (proj.active && proj.owner == i && proj.sentry)
                    {
                        playerSentries.Add(proj);
                    }
                }

                int totalSentries = playerSentries.Count;
                if (totalSentries == 0) continue;

                // 2. Hitung koneksi dan jarak link antar sentry dengan skala 1.5x lipat
                Dictionary<int, int> neighborCounts = new Dictionary<int, int>();
                for (int a = 0; a < playerSentries.Count; a++)
                {
                    neighborCounts[a] = 0;
                    for (int b = 0; b < playerSentries.Count; b++)
                    {
                        if (a == b) continue;

                        float neighborCountForA = neighborCounts.ContainsKey(a) ? neighborCounts[a] : 0;
                        
                        // Rumus radius jangkauan: base 15 blok (240 px) bertambah 1.5x lipat per tetangga
                        float baseRangePixels = 15f * 16f;
                        float currentRangePixels = baseRangePixels * (float)Math.Pow(1.5, neighborCountForA);

                        float distance = Vector2.Distance(playerSentries[a].Center, playerSentries[b].Center);

                        if (distance <= currentRangePixels)
                        {
                            neighborCounts[a]++;

                            // Efek petir tipis (hanya tiap 5 tick sekali agar tidak spam)
                            if (Main.time % 5 == 0 && a < b)
                            {
                                DrawElectricLink(playerSentries[a].Center, playerSentries[b].Center);
                            }
                        }
                    }
                }

                // 3. Terapkan Buff Kecepatan (Fire Rate) berdasarkan jumlah tetangga
                for (int a = 0; a < playerSentries.Count; a++)
                {
                    int neighbors = neighborCounts.ContainsKey(a) ? neighborCounts[a] : 0;
                    if (neighbors > 0)
                    {
                        // Percepat timer sentry (ai[0])
                        playerSentries[a].ai[0] += neighbors * 1.0f;
                    }
                }

                // 4. Jika total sentry >= 5, aktifkan efek homing pada proyektil mereka
                if (totalSentries >= 5)
                {
                    for (int p = 0; p < Main.maxProjectiles; p++)
                    {
                        Projectile proj = Main.projectile[p];
                        if (proj.active && proj.owner == i && !proj.sentry)
                        {
                            // Cek apakah proyektil ini berasal dari jarak dekat sentry pemain
                            NPC target = FindClosestNPC(proj.Center, 600f);
                            if (target != null && target.active)
                            {
                                Vector2 direction = Vector2.Normalize(target.Center - proj.Center);
                                float speed = proj.velocity.Length();
                                // Belokkan arah peluru secara halus ke arah musuh (termasuk Old One's Army)
                                proj.velocity = Vector2.Lerp(proj.velocity, direction * speed, 0.15f);
                            }
                        }
                    }
                }
            }
        }

        private void DrawElectricLink(Vector2 posA, Vector2 posB)
        {
            float distance = Vector2.Distance(posA, posB);
            int steps = Math.Max(2, (int)(distance / 25f)); // Renggang agar tipis

            for (int i = 0; i <= steps; i++)
            {
                float t = i / (float)steps;
                Vector2 spawnPos = Vector2.Lerp(posA, posB, t);

                // Sedikit acak agar bentuknya menyerupai petir
                spawnPos.X += Main.rand.Next(-2, 3);
                spawnPos.Y += Main.rand.Next(-2, 3);

                int d = Dust.NewDust(spawnPos, 0, 0, 226, 0f, 0f, 150, default, 1.0f); // 226 = DustID.Electric
                Main.dust[d].noGravity = true;

                // Menggunakan nomor paket 22 untuk sinkronisasi Dust di server Terraria
                NetMessage.SendData(22, -1, -1, null, d);
            }
        }

        private NPC FindClosestNPC(Vector2 position, float maxRange)
        {
            NPC closestNPC = null;
            float sqrMaxRange = maxRange * maxRange;

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (npc.active && !npc.friendly && npc.lifeMax > 5 && !npc.dontTakeDamage)
                {
                    float sqrDistance = Vector2.DistanceSquared(position, npc.Center);
                    if (sqrDistance < sqrMaxRange)
                    {
                        sqrMaxRange = sqrDistance;
                        closestNPC = npc;
                    }
                }
            }
            return closestNPC;
        }
    }
}
