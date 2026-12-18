/*
TShock, a server mod for Terraria
Copyright (C) 2011-2019 Pryaxis & TShock Contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <http://www.gnu.org/licenses/>.
*/
using Microsoft.Xna.Framework;
using System.Threading.Channels;
using UnifierTSL.Servers;

namespace TShockAPI
{

    public static class SaveManager
    {

        private static readonly WorldSaveQueue<SaveTask> saves = new(Save, ReportFailure);

        static SaveManager() {
            On.Terraria.IO.WorldFileSystemContext._SaveWorld += OnSaveWorld;
            TShock.DisposingEvent += Dispose;
        }

        private static void OnSaveWorld(On.Terraria.IO.WorldFileSystemContext.orig__SaveWorld orig, 
            Terraria.IO.WorldFileSystemContext self, 
            bool useCloudSaving,
            bool resetTime,
            bool useTemps,
            bool canBeSkipped) {

            if (self.root is ServerContext server) {
                OnSaveWorld(server);
            }
            orig(self, useCloudSaving, resetTime, useTemps, canBeSkipped);
        }

        private static void Dispose() {
            saves.Dispose();
            On.Terraria.IO.WorldFileSystemContext._SaveWorld -= OnSaveWorld;
        }

        public static void OnSaveWorld(ServerContext server) {
            var setting = TShock.Config.GetServerSettings(server.Name);
            if (setting.AnnounceSave) {
                try {
                    Utils.Broadcast(server, GetString("Saving world..."), Color.Yellow);
                }
                catch (Exception ex) {
                    server.Log.Error(GetString("World saved notification failed"));
                    server.Log.Error(ex.ToString());
                }
            }
        }

        public static void SaveWorld(ServerContext server, bool wait = true, bool resetTime = false, bool direct = false) {
            if (!TrySaveWorld(server, wait, resetTime, direct))
                throw new IOException($"World save was rejected or failed for {server.Name}.");
        }

        internal static bool TrySaveWorld(ServerContext server, bool wait = true, bool resetTime = false, bool direct = false)
            => saves.Submit(new(server, resetTime, direct), wait);

        private static void Save(SaveTask task) {
            var server = task.Server;
            if (task.Direct) OnSaveWorld(server);
            server.WorldFile.SaveWorld(task.ResetTime);
            if (TShock.Config.GetServerSettings(server.Name).AnnounceSave)
                Utils.Broadcast(server, GetString("World saved."), Color.Yellow);
            server.Log.Info(GetString("World saved at ({0})", server.Main.worldPathName));
        }

        private static void ReportFailure(SaveTask task, Exception error) {
            task.Server.Log.Error(GetString("World save failed"));
            task.Server.Log.Error(error.ToString());
        }

        record SaveTask(ServerContext Server, bool ResetTime, bool Direct)
        {
            public override string ToString() {
                return GetString("ResetTime {0}, Direct {1}", ResetTime, Direct);
            }
        }
    }

    // Single existing storage worker. Completing the writer rejects late requests and drains
    // accepted saves. No polling, global busy flag or per-save background job.
    internal sealed class WorldSaveQueue<T> : IDisposable
    {
        private readonly Channel<Request> channel = Channel.CreateUnbounded<Request>(
            new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
        private readonly Task worker;

        public WorldSaveQueue(Action<T> save, Action<T, Exception> report) {
            worker = DrainAsync(save, report);
        }

        public bool Submit(T item, bool wait) {
            var request = new Request(item);
            if (!channel.Writer.TryWrite(request)) return false;
            if (!wait) return true;
            lock (request) {
                while (request.Success == null) Monitor.Wait(request);
                return request.Success.Value;
            }
        }

        private async Task DrainAsync(Action<T> save, Action<T, Exception> report) {
            await foreach (var request in channel.Reader.ReadAllAsync().ConfigureAwait(false)) {
                bool success = false;
                try {
                    save(request.Item);
                    success = true;
                }
                catch (Exception error) {
                    try { report(request.Item, error); }
                    catch (Exception loggingError) { System.Diagnostics.Trace.TraceError(loggingError.ToString()); }
                }
                finally {
                    lock (request) {
                        request.Success = success;
                        Monitor.PulseAll(request);
                    }
                }
            }
        }

        public void Dispose() {
            channel.Writer.TryComplete();
            worker.GetAwaiter().GetResult();
        }

        private sealed class Request(T item) {
            public readonly T Item = item;
            public bool? Success;
        }
    }
}
