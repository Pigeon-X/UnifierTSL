using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TShockAPI.DB
{
    public class WarpManager
    {
        [Table(Name = "Warps")]
        public class WarpTable
        {
            [Column(DataType = DataType.Int32, IsPrimaryKey = true, IsIdentity = true)]
            public int Id { get; set; }

            [Column(Name = "WarpName", DataType = DataType.VarChar, Length = 50)]
            public required string WarpName { get; set; }

            [Column(DataType = DataType.Int32)]
            public int X { get; set; }

            [Column(DataType = DataType.Int32)]
            public int Y { get; set; }

            [Column(Name = "WorldID", DataType = DataType.VarChar, Length = 50)]
            public required string WorldID { get; set; }

            [Column(DataType = DataType.Text)]
            public required string Private { get; set; }
        }
        readonly Func<DataConnection> _dbFactory;
        // Command readers may run on different world threads. Publish complete snapshots only.
        private readonly object writeGate = new();
        internal volatile Warp[] Warps = [];
        public WarpManager(DataConnection db) {
            _dbFactory = DataConnectionFactory.FromPrototype(db);

            using var localDb = _dbFactory();
            localDb.CreateTable<WarpTable>(tableOptions: TableOptions.CreateIfNotExists);
        }

        /// <summary>
        /// Adds a warp.
        /// </summary>
        /// <param name="x">The X position.</param>
        /// <param name="y">The Y position.</param>
        /// <param name="name">The name.</param>
        /// <returns>Whether the operation succeeded.</returns>
        public bool Add(string worldId, int x, int y, string name) {
            lock (writeGate) {
                if (Find(worldId, name) != null) return false;
                try {
                    using var db = _dbFactory();
                    var table = db.GetTable<WarpTable>();
                    if (table.Insert(() => new WarpTable {
                        X = x,
                        Y = y,
                        WarpName = name,
                        WorldID = worldId,
                        Private = "0"
                    }) > 0) {
                        Warps = [.. Warps, new Warp(worldId, new Point(x, y), name)];
                        return true;
                    }
                }
                catch (Exception ex) {
                    TShock.Log.Error(ex.ToString());
                }
                return false;
            }
        }

        /// <summary>
        /// Reloads all warps.
        /// </summary>
        public void ReloadWarps() {
            lock (writeGate) {
                var snapshot = new List<Warp>();

                using var db = _dbFactory();
                var warps = db.GetTable<WarpTable>().ToList();
                foreach (var warp in warps) {
                    snapshot.Add(new Warp(
                        warp.WorldID,
                        new Point(warp.X, warp.Y),
                        warp.WarpName,
                        (warp.Private ?? "0") != "0"));
                }
                Warps = snapshot.ToArray();
            }
        }

        /// <summary>
        /// Removes a warp.
        /// </summary>
        /// <param name="warpName">The warp name.</param>
        /// <returns>Whether the operation succeeded.</returns>
        public bool Remove(string worldId, string warpName) {
            lock (writeGate) {
                warpName = Find(worldId, warpName)?.Name ?? warpName;
                try {
                    using var db = _dbFactory();
                    var table = db.GetTable<WarpTable>();
                    if (table.Where(w => w.WarpName == warpName && w.WorldID == worldId)
                            .Delete() > 0) {
                        Warps = [.. Warps.Where(w => !Matches(w, worldId, warpName))];
                        return true;
                    }
                }
                catch (Exception ex) {
                    TShock.Log.Error(ex.ToString());
                }
                return false;
            }
        }

        /// <summary>
        /// Finds the warp with the given name.
        /// </summary>
        /// <param name="warpName">The name.</param>
        /// <returns>The warp, if it exists, or else null.</returns>
        private static bool Matches(Warp w, string worldId, string name) => w.WorldID == worldId && w.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

        public Warp? Find(string worldId, string warpName) {
            return Array.Find(Warps, w => Matches(w, worldId, warpName));
        }

        /// <summary>
        /// Sets the position of a warp.
        /// </summary>
        /// <param name="warpName">The warp name.</param>
        /// <param name="x">The X position.</param>
        /// <param name="y">The Y position.</param>
        /// <returns>Whether the operation succeeded.</returns>
        public bool Position(string worldId, string warpName, int x, int y) {
            lock (writeGate) {
                warpName = Find(worldId, warpName)?.Name ?? warpName;
                try {
                    using var db = _dbFactory();
                    var table = db.GetTable<WarpTable>();
                    if (table.Where(w => w.WarpName == warpName && w.WorldID == worldId)
                            .Set(w => w.X, x)
                            .Set(w => w.Y, y)
                            .Update() > 0) {
                        Warps = [.. Warps.Select(w => Matches(w, worldId, warpName) ? new Warp(worldId, new Point(x, y), w.Name, w.IsPrivate) : w)];
                        return true;
                    }
                }
                catch (Exception ex) {
                    TShock.Log.Error(ex.ToString());
                }
                return false;
            }
        }

        /// <summary>
        /// Sets the hidden state of a warp.
        /// </summary>
        /// <param name="warpName">The warp name.</param>
        /// <param name="state">The state.</param>
        /// <returns>Whether the operation succeeded.</returns>
        public bool Hide(string worldId, string warpName, bool state) {
            lock (writeGate) {
                warpName = Find(worldId, warpName)?.Name ?? warpName;
                try {
                    using var db = _dbFactory();
                    var table = db.GetTable<WarpTable>();
                    if (table.Where(w => w.WarpName == warpName && w.WorldID == worldId)
                            .Set(w => w.Private, state ? "1" : "0")
                            .Update() > 0) {
                        Warps = [.. Warps.Select(w => Matches(w, worldId, warpName) ? new Warp(worldId, w.Position, w.Name, state) : w)];
                        return true;
                    }
                }
                catch (Exception ex) {
                    TShock.Log.Error(ex.ToString());
                }
                return false;
            }
        }
    }
    /// <summary>
    /// Represents a warp.
    /// </summary>
    public class Warp
    {
        public string WorldID { get; set; }
        /// <summary>
        /// Gets or sets the name.
        /// </summary>
        public string Name { get; set; }
        /// <summary>
        /// Gets or sets the warp's privacy state.
        /// </summary>
        public bool IsPrivate { get; set; }
        /// <summary>
        /// Gets or sets the position.
        /// </summary>
        public Point Position { get; set; }

        public Warp(string worldId, Point position, string name, bool isPrivate = false) {
            WorldID = worldId;
            Name = name;
            Position = position;
            IsPrivate = isPrivate;
        }
    }
}
