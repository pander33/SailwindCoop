using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // Old compat:pet / compat:tarps are never overwritten. Their numeric keys describe an extinct
        // routing graph, not an owner. New sidecars have their own format and byte/count bounds.
        internal const string StablePets = "compat:pet-vessel-v1", StableTarps = "compat:tarp-anchors-v1";
        private const int MaxStableBytes = 8 * 1024 * 1024;
        private IReadOnlyDictionary<ushort,uint> _scopeBoats;
        private IReadOnlyList<ModCompatSenderContext> _scopePeers;
        private readonly Dictionary<Guid, int> _petScenes = new Dictionary<Guid,int>();
        private readonly Dictionary<Guid, byte[]> _vesselPets = new Dictionary<Guid, byte[]>();
        private readonly Dictionary<uint, LivePet> _livePets = new Dictionary<uint, LivePet>();
        private readonly Dictionary<uint, PetWitness> _petWriters = new Dictionary<uint, PetWitness>();
        private readonly HashSet<string> _scopeWarnings = new HashSet<string>(StringComparer.Ordinal);
        private bool _petStoreBlocked, _tarpStoreBlocked;
        private sealed class LivePet
        {
            internal uint Session, Epoch, BoatSet;
            internal float X, Z;
            internal byte[] Frame;
        }
        private sealed class PetWitness
        {
            internal Guid Vessel;
            internal uint Bubble, Epoch;
            internal PetGeneration Animals;
            internal byte[] Frame;
        }

        // Only a short-lived witness of the same, continuously elected simulator may use
        // Unity generations to prove a move. Never serialize or equate them between writers.
        private struct PetGeneration
        {
            internal int Dog,Cat,Bird;
            internal bool Matches(PetGeneration other) => (Dog!=0 || Cat!=0 || Bird!=0) &&
                Dog==other.Dog && Cat==other.Cat && Bird==other.Bird;
        }

        private void ScopeWarning(string key, string reason)
        {
            if (OptionalRouteLog != null && _scopeWarnings.Add(key))
                OptionalRouteLog("[ModCompat] " + reason);
        }

        internal void ReportStableScopeWarnings()
        {
            if (_db.Sidecars.ContainsKey(SidecarPet) || _db.Sidecars.ContainsKey(SidecarTarps))
                ScopeWarning("legacy", "Legacy FurstMate/Tent and Plank bubble snapshots have no proven owner. Original sidecars were kept for recovery, not routed to another crew. Only a verified dog purchase world can be restored globally.");
            if (_petStoreBlocked || _tarpStoreBlocked)
                ScopeWarning("unreadable", "An unreadable scoped pet or tarp sidecar was preserved. Writes to that store are disabled until it is recovered.");
        }

        private void ResetStableScopes()
        {
            _scopeBoats = null; _scopePeers = null;
            _petScenes.Clear(); _vesselPets.Clear(); _livePets.Clear(); _petWriters.Clear(); _scopeWarnings.Clear();
            _tarpRecords.Clear(); _tarpTombstones.Clear(); _views.Clear();
            _petStoreBlocked = _tarpStoreBlocked = false;
        }

        private void RefreshStableRoutes(IReadOnlyList<ModCompatSenderContext> peers,
            IReadOnlyDictionary<ushort,uint> boats, IWorldServerTransport transport)
        {
            _scopeBoats = boats; _scopePeers = peers;
            if (_livePets.Count != 0)
                foreach (var k in new List<uint>(_livePets.Keys))
                    if (!SamePetSimulator(k, _livePets[k])) _livePets.Remove(k);
            if (_petWriters.Count != 0)
                foreach (var k in new List<uint>(_petWriters.Keys))
                    if (!ActiveWitness(k, _petWriters[k])) _petWriters.Remove(k);
            RefreshStableViews(transport);
        }

        private bool ActiveWitness(uint session, PetWitness witness)
        {
            if (_scopePeers != null)
                for (int i=0; i<_scopePeers.Count; i++)
                {
                    var p = _scopePeers[i];
                    if (p != null && p.IsPlaying && p.SessionId == session && p.BubbleId == witness.Bubble &&
                        p.BubbleEpoch == witness.Epoch && p.IsBubbleLeader && VesselVisible(witness.Vessel, p.BubbleId)) return true;
                }
            return false;
        }
        private bool SamePetSimulator(uint bubble, LivePet live)
        {
            var leader = FindBubbleLeader(_scopePeers, bubble);
            if (leader == null || leader.SessionId != live.Session || live.Frame==null &&
                (live.Epoch!=leader.BubbleEpoch || live.BoatSet!=leader.BoatSetRevision)) return false;
            // An opaque mixed scene has no safe projection once its leader or its set of vessels changes.
            // An anchorless EMPTY-animal
            // baseline can still be recovered from the same live simulator at this spot.
            double dx=(double)leader.RealPos.x-live.X, dz=(double)leader.RealPos.z-live.Z;
            return dx*dx+dz*dz <= BubbleClusterer.MergeBaseMeters*BubbleClusterer.MergeBaseMeters;
        }

        private bool VesselVisible(Guid id, uint bubble) =>
            bubble != 0 && _scopeBoats != null && _db.Vessels.TryGetValue(id, out var v) && !v.IsStored &&
            _scopeBoats.TryGetValue(v.BoatIndex, out uint current) && current == bubble;

        private static bool PurchaseWorldFrame(byte[] frame)
        {
            if (frame == null || frame.Length != 1+8+16 || frame[0] != 7) return false;
            for (int i=9; i<frame.Length; i++) if (frame[i] != 0) return true;
            return false;
        }

        private static bool ReadPetAnchor(byte[] data, out int index) => ReadPetAnchor(data,out index,out _);
        private static bool ReadPetAnchor(byte[] data, out int index, out PetGeneration animals)
        {
            // Scene indices are genuine attachment references in the vendor's saves. Never take the
            // sender's crew, nearest boat, or a Unity object's transient generation as the owner.
            index = -1; animals=default;
            try
            {
                using var r = new BinaryReader(new MemoryStream(data, false), Encoding.UTF8);
                if (r.ReadByte() != 1) return false;
                r.ReadInt64();
                if (r.ReadString().Length != 0) return false; // opaque home placement aggregate
                string dog = r.ReadString(); string dogGen=r.ReadString(); r.ReadSingle(); r.ReadInt32();
                string cat = r.ReadString(); string catGen=r.ReadString(); r.ReadSingle(); r.ReadBoolean(); r.ReadBoolean();
                int bird = r.ReadInt32(), birdIndex = r.ReadInt32();
                r.ReadInt32(); r.ReadSingle(); r.ReadSingle();
                int found = -1;
                bool Add(int scene)
                {
                    if (scene <= 0 || scene > ushort.MaxValue || found >= 0 && scene != found) return false;
                    found = scene; return true;
                }
                bool Save(string value)
                {
                    if (value.Length == 0) return true;
                    string[] parts = value.Split('|');
                    return parts.Length >= 8 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int scene) && Add(scene);
                }
                if (r.BaseStream.Position != r.BaseStream.Length || !Save(dog) || !Save(cat) || bird != 0 && !Add(birdIndex)) return false;
                if(!int.TryParse(dogGen,NumberStyles.Integer,CultureInfo.InvariantCulture,out animals.Dog) ||
                    !int.TryParse(catGen,NumberStyles.Integer,CultureInfo.InvariantCulture,out animals.Cat) ||
                    (dog.Length==0)!=(animals.Dog==0) || (cat.Length==0)!=(animals.Cat==0)) return false;
                animals.Bird=bird; index = found; return true;
            }
            catch (Exception e) when (e is IOException || e is FormatException || e is ArgumentException) { return false; }
        }

        private void RememberPetWorld(ModCompatSenderContext sender, byte[] data)
        {
            bool proven = ReadPetAnchor(data, out int scene, out var animals);
            Guid anchor = Guid.Empty;
            if (proven && scene >= 0 && _db.TryGetVesselByBoatIndex((ushort)scene, out var vessel) && VesselVisible(vessel.VesselId, sender.BubbleId))
                anchor = vessel.VesselId;
            else if (proven && scene < 0 && _petWriters.TryGetValue(sender.SessionId, out var proof) && ActiveWitness(sender.SessionId, proof) &&
                _vesselPets.TryGetValue(proof.Vessel,out var observed) && ReferenceEquals(observed,proof.Frame))
                anchor = proof.Vessel; // the *same* simulator just removed its known pet
            if (anchor != Guid.Empty && !_petStoreBlocked)
            {
                Guid moved=Guid.Empty;
                if(scene>=0 && _petWriters.TryGetValue(sender.SessionId,out var last) && last.Vessel!=anchor &&
                    last.Animals.Matches(animals) && ActiveWitness(sender.SessionId,last) &&
                    _vesselPets.TryGetValue(last.Vessel,out var prior) && ReferenceEquals(prior,last.Frame))
                {
                    if (_petScenes.TryGetValue(anchor,out int occupied) && occupied>=0)
                    {
                        ScopeWarning("pet-move-overlap","FurstMate moved into an already occupied vessel. Both durable records were kept; live relay only.");
                        _petWriters.Remove(sender.SessionId); return;
                    }
                    moved=last.Vessel;
                }
                if (!StableSidecarRoom(StablePets) || !_vesselPets.ContainsKey(anchor) && moved==Guid.Empty && _vesselPets.Count >= MaxActiveEntities ||
                    PetByteBudget(anchor, data.Length) - (moved==Guid.Empty?0:_vesselPets[moved].Length) > MaxStableBytes)
                {
                    ScopeWarning("pet-full", "Scoped pet storage is full; previous snapshots were preserved."); return;
                }
                _livePets.Remove(sender.BubbleId);
                bool changed=moved!=Guid.Empty || !_vesselPets.TryGetValue(anchor,out var oldFrame) || !SamePetContents(oldFrame,data);
                if (moved!=Guid.Empty) { _vesselPets.Remove(moved); _petScenes.Remove(moved); }
                if (changed) { _vesselPets[anchor]=(byte[])data.Clone(); _petScenes[anchor]=scene; SaveStablePets(); }
                _petWriters[sender.SessionId]=new PetWitness {Vessel=anchor,Bubble=sender.BubbleId,Epoch=sender.BubbleEpoch,
                    Animals=animals,Frame=_vesselPets[anchor]};
                return;
            }
            _petWriters.Remove(sender.SessionId);
            // A vendor singleton snapshot can mix animals and homes across vessels. Relay the
            // author's current scene, but never checkpoint or transplant it as any one crew's pets.
            if (proven && scene < 0 && sender.BubbleId != 0)
                _livePets[sender.BubbleId] = new LivePet { Session=sender.SessionId, X=sender.RealPos.x, Z=sender.RealPos.z, Frame=(byte[])data.Clone() };
            else
            {
                if(sender.BubbleId!=0) _livePets[sender.BubbleId]=new LivePet
                    {Session=sender.SessionId,Epoch=sender.BubbleEpoch,BoatSet=sender.BoatSetRevision,X=sender.RealPos.x,Z=sender.RealPos.z,Frame=null};
                ScopeWarning("pet-scope", "FurstMate snapshot has mixed or unrecognized pet/home anchors. Live relay only; earlier vessel snapshots remain intact.");
            }
        }

        private bool StableSidecarRoom(string key) => _db.Sidecars.ContainsKey(key) || CheckpointWriter.HasSidecarRoom(_db,1);
        private static bool SamePetContents(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            // Bytes 1..8 are the transient producer tick; do not rewrite an unchanged durable world.
            for(int i=9; i<a.Length; i++) if(a[i]!=b[i]) return false;
            return true;
        }

        private long PetByteBudget(Guid replacing, int n)
        {
            long length = n;
            foreach (var p in _vesselPets) if (p.Key != replacing) length += p.Value.Length;
            return length;
        }

        private bool HasUnprojectablePets(uint bubble)
        {
            // Called only when no canonical frame could be composed. A living durable row
            // (including an oversized remap) or unresolved *current* live row warrants no clear.
            if(_livePets.TryGetValue(bubble,out var live) && live.Frame==null && SamePetSimulator(bubble,live)) return true;
            foreach(var pair in _petScenes)
                if(pair.Value>=0 && VesselVisible(pair.Key,bubble)) return true;
            return false;
        }
        private bool TryStablePetBaseline(uint bubble, out byte[] frame)
        {
            frame = null;
            if (bubble == 0) return false;
            // Mixed live snapshots were already routed; do not overwrite them with a stale single-vessel baseline.
            if(_livePets.TryGetValue(bubble,out var opaque) && opaque.Frame==null && SamePetSimulator(bubble,opaque)) return false;
            Guid found=Guid.Empty,empty=Guid.Empty;
            foreach (var p in _vesselPets)
            {
                if (!VesselVisible(p.Key,bubble)) continue;
                if (_petScenes[p.Key]<0)
                { if(empty==Guid.Empty || p.Key.CompareTo(empty)<0) empty=p.Key; continue; }
                if (found != Guid.Empty) return false; // cannot project two living aggregates into one vendor singleton
                found=p.Key;
            }
            if(found==Guid.Empty) found=empty;
            if(found!=Guid.Empty) frame=_vesselPets[found];
            if (found != Guid.Empty)
            {
                if (!_petScenes.TryGetValue(found,out int oldScene)) return false;
                int scene = _db.Vessels[found].BoatIndex;
                if (oldScene >= 0 && oldScene != scene)
                {
                    var rebound = RebindPetAnchor(frame,scene);
                    if (rebound.Length>PetMessage.MaxBytes) { ScopeWarning("pet-rebind","A remapped pet frame exceeds the packet bound; its original was kept."); return false; }
                    _petScenes[found]=scene; _vesselPets[found]=frame=rebound;
                }
                return true;
            }
            if (_livePets.TryGetValue(bubble, out var live) && SamePetSimulator(bubble, live)) { frame = live.Frame; return true; }
            return false;
        }

        private static readonly byte[] EmptyPetView = MakeEmptyPetView();
        private static byte[] MakeEmptyPetView()
        {
            // Viewer-only complete vendor frame. Never passed to persistence or treated as a removal witness.
            using var buffer=new MemoryStream(); using var w=new BinaryWriter(buffer);
            w.Write((byte)1); w.Write(0L); w.Write("");
            w.Write(""); w.Write("0"); w.Write(0f); w.Write(-1);
            w.Write(""); w.Write("0"); w.Write(0f); w.Write(false); w.Write(false);
            w.Write(0); w.Write(-1); w.Write(0); w.Write(0f); w.Write(1f); w.Flush(); return buffer.ToArray();
        }

        // Only called on a completely parsed, single-vessel frame. The GUID is durable; the
        // numeric vendor scene address inside the replay is not (a vessel can be re-indexed).
        private static byte[] RebindPetAnchor(byte[] frame, int scene)
        {
            using var r = new BinaryReader(new MemoryStream(frame,false));
            using var buffer = new MemoryStream(); using var w = new BinaryWriter(buffer);
            string Rebind(string save)
            {
                if(save.Length == 0) return save;
                var fields = save.Split('|'); fields[1] = scene.ToString(CultureInfo.InvariantCulture);
                return string.Join("|",fields);
            }
            w.Write(r.ReadByte()); w.Write(r.ReadInt64()); w.Write(r.ReadString());
            w.Write(Rebind(r.ReadString())); w.Write(r.ReadString()); w.Write(r.ReadSingle()); w.Write(r.ReadInt32());
            w.Write(Rebind(r.ReadString())); w.Write(r.ReadString()); w.Write(r.ReadSingle()); w.Write(r.ReadBoolean()); w.Write(r.ReadBoolean());
            int bird = r.ReadInt32(), original = r.ReadInt32(); w.Write(bird); w.Write(bird==0 ? original : scene);
            w.Write(r.ReadInt32()); w.Write(r.ReadSingle()); w.Write(r.ReadSingle()); w.Flush();
            return buffer.ToArray();
        }

        private void SaveStablePets() => WriteSidecar(StablePets, w =>
        {
            w.Write(_vesselPets.Count);
            foreach (var id in SortedPetIds())
            { w.Write(id.ToByteArray()); var data=_vesselPets[id]; w.Write(data.Length); w.Write(data); }
            w.Write(_petDogPurchaseWorldData?.Length ?? 0);
            if (_petDogPurchaseWorldData != null) w.Write(_petDogPurchaseWorldData);
        });
        private List<Guid> SortedPetIds() { var ids = new List<Guid>(_vesselPets.Keys); ids.Sort(); return ids; }

        private static byte[] ExactBytes(BinaryReader r, int length)
        {
            if (length < 0 || length > r.BaseStream.Length-r.BaseStream.Position) throw new InvalidDataException("Truncated scoped record.");
            return r.ReadBytes(length);
        }

        private void LoadPet()
        {
            // Pre-v3: skip ALL unbound state, regardless of how plausible its scene indices look;
            // this was a different topology with no validated assignment at the time of writing.
            ReadSidecar(SidecarPet, r =>
            {
                int header = r.ReadInt32();
                if (header == -2)
                {
                    int count = ReadBoundedCount(r,MaxActiveEntities);
                    for (int i=0; i<count; i++) { r.ReadUInt32(); SkipOldPet(r, ReadBoundedCount(r,PetMessage.MaxBytes)); }
                }
                else if (header >= 0 && header <= PetMessage.MaxBytes) SkipOldPet(r,header);
                else return;
                if (r.BaseStream.Position == r.BaseStream.Length) return;
                int size = ReadBoundedCount(r,PetMessage.MaxBytes);
                if (size != 25 || size != r.BaseStream.Length-r.BaseStream.Position) return;
                var token = ExactBytes(r,size);
                if (PurchaseWorldFrame(token)) _petDogPurchaseWorldData = token;
            });
            if (!_db.Sidecars.ContainsKey(StablePets)) return;
            _petStoreBlocked = true;
            ReadSidecar(StablePets, r =>
            {
                if (r.BaseStream.Length > MaxStableBytes + MaxActiveEntities*20 + 64) return;
                var rows = new Dictionary<Guid,byte[]>(); int count = ReadBoundedCount(r,MaxActiveEntities);
                for (int i=0; i<count; i++)
                {
                    var id = new Guid(ExactBytes(r,16)); var data = ExactBytes(r,ReadBoundedCount(r,PetMessage.MaxBytes));
                    if (id == Guid.Empty || !ReadPetAnchor(data,out _)) return;
                    rows.Add(id,data);
                }
                var token = ExactBytes(r,ReadBoundedCount(r,25));
                if (token.Length != 0 && !PurchaseWorldFrame(token) || r.BaseStream.Position != r.BaseStream.Length) return;
                foreach (var p in rows)
                { _vesselPets.Add(p.Key,p.Value); ReadPetAnchor(p.Value,out int scene); _petScenes.Add(p.Key,scene); }
                _petDogPurchaseWorldData = token.Length > 0 ? token : null; _petStoreBlocked = false;
            });
            ReportStableScopeWarnings();
        }
        private static void SkipOldPet(BinaryReader r, int size)
        {
            if (size > r.BaseStream.Length-r.BaseStream.Position) throw new InvalidDataException("Truncated legacy pet record.");
            r.BaseStream.Position += size;
        }
    }
}
