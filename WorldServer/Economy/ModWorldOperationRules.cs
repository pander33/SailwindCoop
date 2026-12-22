using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

namespace SailwindCoop.WorldServer
{
    // Game observations are detached. An author builds the expected operation from the selected inputs and
    // authoritative world data. It is not given client prices, replacement values, outputs or mod-state writes.
    internal sealed class ModWorldRecipeContext
    {
        internal readonly Guid RequestId;
        internal readonly PlayerRecord Player;
        internal readonly int[] Wallet;
        internal readonly ItemRecord[] ToConsume, ToUpdate;
        internal readonly EconomyEngine.BoatView[] SelectedBoats;
        internal ModWorldRecipeContext(Guid id, PlayerRecord player, int[] wallet, ItemRecord[] consume,
            ItemRecord[] update, EconomyEngine.BoatView[] boats)
        {
            RequestId = id; Player = player; Wallet = wallet; ToConsume = consume; ToUpdate = update; SelectedBoats = boats;
        }
    }

    public sealed partial class EconomyEngine
    {
        private sealed class Recipe : IDisposable
        {
            internal readonly EconomyEngine Owner;
            internal readonly ulong Key;
            internal readonly Func<ModWorldRecipeContext, Wire.Request> Build;
            internal Recipe(EconomyEngine owner, ulong key, Func<ModWorldRecipeContext, Wire.Request> build)
            { Owner=owner; Key=key; Build=build; }
            public void Dispose()
            {
                lock (Owner._txLock)
                    if (Owner._modWorldRecipes.TryGetValue(Key, out var current) && ReferenceEquals(current, this))
                        Owner._modWorldRecipes.Remove(Key);
            }
        }
        private readonly Dictionary<ulong, Recipe> _modWorldRecipes = new Dictionary<ulong, Recipe>();
        private static ulong RecipeKey(uint mod, ushort schema) => ((ulong)mod << 16) | schema;
        internal bool HasModWorldRecipe(uint mod, ushort schema)
        {
            lock (_txLock) return _modWorldRecipes.ContainsKey(RecipeKey(mod, schema));
        }

        // Only a trusted, in-process world authority installs an exact recipe, never a joining client.
        // One owner per mod/schema; registration isn't inferred from a client flag, name, or generic RPC endpoint.
        internal IDisposable RegisterModWorldRecipe(uint mod, ushort schema, Func<ModWorldRecipeContext, Wire.Request> build)
        {
            if (mod == 0 || schema == 0 || build == null) throw new ArgumentException("Expected a mod, schema and recipe.");
            lock (_txLock)
            {
                ulong key=RecipeKey(mod,schema);
                if (_modWorldRecipes.ContainsKey(key)) throw new InvalidOperationException("This mod already has a world recipe.");
                var installed=new Recipe(this,key,build);
                _modWorldRecipes.Add(key, installed);
                return installed;
            }
        }

        // Only transport-independent fields visible to a recipe are captured. In particular we don't
        // serialize rigging arrays, whole savefiles, Unity objects, or invite/plugin/session handles here.
        internal sealed class BoatView
        {
            internal Guid Id, Owner;
            internal ushort Index;
            internal int Prefab;
            internal bool Stored;
            internal UnityEngine.Vector3 RealPos;
        }

        private ModWorldRecipeContext CaptureRecipe(Guid actor, Wire.Request request, out byte[] cut)
        {
            cut=null;
            if (!_db.Players.TryGetValue(actor, out var player)) return null;
            var wallet=ResolveActiveWallet(player,out _);
            if(wallet==null || wallet.Length!=4) return null;
            cut=EncodeFacts(w => {
                WorldDatabase.WritePlayer(w,player,7);
                foreach(var val in wallet) w.Write(val);
                foreach(var input in request.Consumed.Concat(request.Updated))
                {
                    bool exists=_db.Items.TryGetValue(input.Id,out var row);
                    w.Write(exists); if(exists) WorldDatabase.WriteItem(w,row,7);
                }
                foreach(var s in request.Created)
                {
                    VesselRecord v=null;
                    bool exists=s.BoatIndex.HasValue && _db.TryGetVesselByBoatIndex(s.BoatIndex.Value,out v);
                    w.Write(exists);
                    if(!exists)continue;
                    w.Write(v.VesselId.ToByteArray()); w.Write(v.OwnerCrewId.ToByteArray()); w.Write(v.BoatIndex);
                    w.Write(v.PrefabIndex); w.Write(v.IsStored); w.Write(v.RealPos.x); w.Write(v.RealPos.y); w.Write(v.RealPos.z);
                }
            });
            // Read only what is in the authoritative cut. Runtime-only fields not represented by this
            // format cannot influence one evaluation and silently disappear from the second validation.
            using(var bytes=new MemoryStream(cut,false))
            using(var r=new BinaryReader(bytes))
            {
                var copy=WorldDatabase.ReadPlayer(r,7);
                var funds=new int[4]; for(int i=0;i<funds.Length;i++)funds[i]=r.ReadInt32();
                ItemRecord[] Read(int count)
                {
                    var items=new ItemRecord[count];
                    for(int i=0;i<count;i++)if(r.ReadBoolean())items[i]=WorldDatabase.ReadItem(r,7);
                    return items;
                }
                var consumed=Read(request.Consumed.Length);var updated=Read(request.Updated.Length);
                var boats=new BoatView[request.Created.Length];
                for(int i=0;i<boats.Length;i++)if(r.ReadBoolean())
                    boats[i]=new BoatView{Id=new Guid(r.ReadBytes(16)),Owner=new Guid(r.ReadBytes(16)),Index=r.ReadUInt16(),
                        Prefab=r.ReadInt32(),Stored=r.ReadBoolean(),RealPos=new UnityEngine.Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle())};
                return new ModWorldRecipeContext(request.Id,copy,funds,consumed,updated,boats);
            }
        }
        private static bool RecipeMatches(Recipe installed, ModWorldRecipeContext context, byte[] identity)
        {
            try
            {
                var expected=installed.Build(context);
                return expected!=null && !expected.StatusOnly && expected.Id==context.RequestId &&
                       Wire.IntentHash(expected).SequenceEqual(identity);
            }
            catch(Exception) { return false; } // Bad or unavailable authoring never authorizes or charges a player.
        }
    }

    public sealed partial class ServerModCompatCoordinator
    {
        internal Func<uint, ushort, bool> HasModWorldRecipe;
    }
}
