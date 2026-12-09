using System;using System.Collections.Generic;using System.IO;using Colossal.Serialization.Entities;using Game;using UnityEngine;
namespace MedianGrassReplacement.Systems
{
    internal static class GlobalSurfacePolicy
    {
        internal static string LegacyChoice(int mode,string first,string second,string fallback)=>mode==0?"":string.IsNullOrWhiteSpace(mode==1?first:second)?fallback:mode==1?first:second;
        internal static float RoadUv(float value)=>float.IsNaN(value)||float.IsInfinity(value)?.16f:Math.Max(.01f,Math.Min(1f,value));
        internal static float SidewalkTiling(float value)=>SidewalkRepeatPolicy.Repeats(value);
        internal static int AssetKind(string name,string shader)
        {
            if(!NativeAreaMaterialPolicy.Shader(shader))return 0;
            // Exact renderer copies only; no substring-based surface expansion.
            if(name==VanillaSurfacePolicy.AreaBatchName("Pavement Surface 01"))return 4;
            if(name==VanillaSurfacePolicy.AreaBatchName("Pavement Surface 02"))return 2;
            return 0;
        }
        // Native surface names, not network families: excluding every material
        // referenced by a quay-capable road would also exclude normal sidewalks.
        internal static bool ProtectedWaterfront(string name)
        {
            string key=(name??"").ToLowerInvariant();
            return key.Contains("pier")||key.Contains("quay")||key.Contains("jetty")
                ||key.Contains("boardwalk")||key.Contains("pontoon");
        }
        // Dedicated native bicycle PATH surfaces, shared by paths, bicycle
        // bridges and bicycle quays. Road bicycle lanes use BikeLane150cm.
        // Accept the renderer wrapper and optional native 128-bit surface ID;
        // do not turn this into a broad "bike"/"path" substring exclusion.
        internal static bool ProtectedBicyclePath(string name)
        {
            if(string.IsNullOrEmpty(name))return false;
            if(name.StartsWith("Batch (",StringComparison.Ordinal)&&name.EndsWith(")",StringComparison.Ordinal))
                name=name.Substring(7,name.Length-8);
            int separator=name.LastIndexOf('_');
            if(separator>=0&&name.Length-separator-1==32)
            {
                for(int i=separator+1;i<name.Length;i++)
                    if(!Uri.IsHexDigit(name[i]))return false;
                name=name.Substring(0,separator);
            }
            return name=="BikePathPavement300cm"||name=="BikePathPavement800cm"
                ||name=="BikePathPavementMiddle300cm"||name=="BikePathPavementMiddle800cm"
                ||name=="BikePathPavementSide0cm";
        }
        // Game 1.7 replaced the shared road material (Batch (road_*), road and
        // sidewalk) with this exact asphalt surface. Its _BaseColorMap is the
        // native sidewalk texture. Only this identity gains the sidewalk role;
        // every other asphalt material stays road-only.
        internal const string SharedRoad17="Batch (Asphalt_d74ffe82ee95e2cdef1ca37aa95e5ff6)";
        internal const string SharedRoad17Sidewalk="ConcreteSidewalk_BaseColor_a5e22d1883713b982c03383ddb632496";
        internal static bool IsSharedRoad17(string name)=>string.Equals(name,SharedRoad17,StringComparison.Ordinal);
        internal static bool SharedRoad17SidewalkSource(string textureName)=>!string.IsNullOrEmpty(textureName)&&textureName.StartsWith(SharedRoad17Sidewalk,StringComparison.Ordinal);
        internal static int Kind(string name,string shader)
        {
            if(shader!="BH/NetCompositionMeshLitShader")return 0;
            if(ProtectedWaterfront(name)||ProtectedBicyclePath(name))return 0;
            if(IsSharedRoad17(name))return 3;
            string key=(name??"").ToLowerInvariant();
            foreach(var excluded in new[]{"grass","curb","kerb","marking","paint","decal","rail","gravel","dirt"})if(key.Contains(excluded))return 0;
            if(key.StartsWith("batch (road_",StringComparison.Ordinal)||key.Replace("_","").Replace(" ","").Contains("parkingroad")||key.Replace("_","").Replace(" ","").Contains("parkinglotroad"))return 3; // Native shared road/sidewalk material observed in the game log.
            if(key.Contains("sidewalk")||key.Contains("pavement")||key.Contains("paver")||key.Contains("footpath"))return 2;
            return key.Contains("asphalt")||key.Contains("tarmac")||key.Contains("road surface")?1:0;
        }
    }
    // Runtime material edits only: no prefab, composition, lane or saved network mutation.
    public partial class GlobalSurfaceMaterialSystem:GameSystemBase
    {
        private sealed class Patch {internal Material Material;internal string Property;internal int Role;internal Texture Before,Applied;}
        private readonly Dictionary<(Material,string),Patch> _patches=new Dictionary<(Material,string),Patch>();
        private readonly VanillaSurfaceOwnership _vanilla=new VanillaSurfaceOwnership();
        private Unity.Entities.EntityQuery _areaConfigurations;
        protected override void OnCreate()
        {
            base.OnCreate();
            _areaConfigurations=GetEntityQuery(Unity.Entities.ComponentType.ReadOnly<Game.Prefabs.PrefabData>(),Unity.Entities.ComponentType.ReadOnly<Game.Prefabs.AreasConfigurationData>());
        }
        private static IEnumerable<Game.Prefabs.AreaPrefab> PavementPrefabs(Game.Prefabs.PrefabSystem prefabs)
        {
            foreach(string name in new[]{"Pavement Surface 01","Pavement Surface 02"})
                if(prefabs.TryGetPrefab(new Game.Prefabs.PrefabID(nameof(Game.Prefabs.SurfacePrefab),name),out var prefab)
                    &&prefab is Game.Prefabs.SurfacePrefab surface)yield return surface;
        }
        private void RefreshAreaCatalog()
        {
            var prefabs=World.GetExistingSystemManaged<Game.Prefabs.PrefabSystem>();
            if(prefabs==null)return;
            Material fallback=null;
            using(var configs=_areaConfigurations.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach(var entity in configs)if(prefabs.TryGetPrefab<Game.Prefabs.AreasConfigurationPrefab>(entity,out var config)&&config.isBuiltin)
                {fallback=config.m_RenderedAreaMaterial;break;}
            _vanilla.BeginAreas(fallback);
            var renderer=World.GetExistingSystemManaged<Game.Rendering.AreaBatchSystem>();
            // Explicit/change-triggered discovery only; retain managed materials,
            // not native renderer views. Unknown renderer layouts stay untouched.
            foreach(var prefab in PavementPrefabs(prefabs))
                {
                    _vanilla.AddAreaPrefab(prefab);
                    if(Mod.Settings.SurfaceTexturesOnAssets&&prefabs.TryGetEntity(prefab,out var entity)
                        &&EntityManager.HasComponent<Game.Prefabs.RenderedAreaData>(entity))
                        _vanilla.BindAreaMaterial(prefab,NativeAreaMaterials.Read(renderer,EntityManager.GetComponentData<Game.Prefabs.RenderedAreaData>(entity).m_BatchIndex));
                }
        }
        private sealed class UvPatch {internal Material Material;internal string Property;internal bool Scalar,Road;internal float BeforeFloat,AppliedFloat;internal Vector2 BeforeScale,AppliedScale;}
        private readonly Dictionary<(Material,string),UvPatch> _uvPatches=new Dictionary<(Material,string),UvPatch>();
        private Texture2D _roadTexture,_walkTexture;
        private readonly List<string> _loadErrors=new List<string>();
        private readonly Dictionary<string,Texture2D> _textures=new Dictionary<string,Texture2D>(StringComparer.OrdinalIgnoreCase);
        private Material[] refreshMaterials;
        private IEnumerable<Material> RefreshMaterials() => refreshMaterials ?? Resources.FindObjectsOfTypeAll<Material>();
        private long _bytes;private bool _active;private static bool _refresh=true,_discover,_uvRefresh;private static float _quietUntil,_discoverBy;
        internal static string Status="Global surfaces: Vanilla.";
        internal static void RequestRefresh(){_refresh=true;}
        private static int _uvRevision;
        private int _seenUvRevision;
        private int _appliedSidewalkRepeats = 1;
        private readonly HashSet<string> _repeatFailures = new HashSet<string>();
        private float _uvQuietUntil;
        internal static void RequestUvRefresh(){_uvRefresh=true;unchecked{_uvRevision++;}}
        internal static void NotifyRenderActivity(){if(Mod.Settings==null||Mod.Settings.DisableTextureReplacement||(string.IsNullOrWhiteSpace(Mod.Settings.GlobalRoadTexture)&&string.IsNullOrWhiteSpace(Mod.Settings.GlobalSidewalkTexture)))return;float now=UnityEngine.Time.realtimeSinceStartup;if(!_discover)_discoverBy=now+2f;_discover=true;_quietUntil=now+.35f;}
        private Texture2D Load(string path)
        {
            path=SurfaceTextureCatalog.Resolve(path??"");if(string.IsNullOrWhiteSpace(path))return null;
            var file=new FileInfo(Path.GetFullPath(path.Trim().Trim('"')));string key=file.FullName+"|"+file.Length+"|"+file.LastWriteTimeUtc.Ticks;
            if(_textures.TryGetValue(key,out var cached))return cached;
            string error;var texture=FileTextureLoader.LoadPng(file.FullName,false,out error,false,128L*1024*1024,4096);
            if(texture==null)throw new InvalidOperationException(error);
            if(!SurfaceUpgradePolicy.FitsBudget(texture.width,texture.height,_bytes)){UnityEngine.Object.Destroy(texture);throw new InvalidOperationException("Global texture cache budget reached; other live materials still retain cached textures. Disable competing replacements or choose smaller images.");}
            _bytes+=(long)texture.width*texture.height*16/3;texture.wrapMode=TextureWrapMode.Repeat;_textures[key]=texture;return texture;
        }
        internal void Restore(bool dispose)
        {
            foreach(var patch in _uvPatches.Values)if(patch.Material!=null&&patch.Material.HasProperty(patch.Property))
            {
                if(patch.Scalar){if(patch.Material.GetFloat(patch.Property)==patch.AppliedFloat)patch.Material.SetFloat(patch.Property,patch.BeforeFloat);}
                else if(patch.Material.GetTextureScale(patch.Property)==patch.AppliedScale)patch.Material.SetTextureScale(patch.Property,patch.BeforeScale);
            }
            _uvPatches.Clear();
            foreach(var patch in _patches.Values)if(patch.Material!=null&&patch.Material.HasProperty(patch.Property)&&MaterialOwnership.CanRestore(true,patch.Material.GetTexture(patch.Property),patch.Applied))patch.Material.SetTexture(patch.Property,patch.Before);
            _patches.Clear();if(dispose)
            {
                // A copied material or a later third-party edit may still hold
                // one of our textures. Never destroy it while it is referenced.
                var retained=_textures.Count>0?ReferencedTextures():new HashSet<Texture>();var released=new List<string>();
                foreach(var pair in _textures)if(pair.Value==null||!retained.Contains(pair.Value))
                {if(pair.Value!=null)UnityEngine.Object.Destroy(pair.Value);released.Add(pair.Key);}
                foreach(var key in released)_textures.Remove(key);
                _bytes=0;foreach(var texture in _textures.Values)if(texture!=null)_bytes+=(long)texture.width*texture.height*16/3;
                _roadTexture=_walkTexture=null;_loadErrors.Clear();
            }
        }
        private void RecoverUntrackedAreas()
        {
            var map=Colossal.IO.AssetDatabase.AssetDatabase.global?.resources?.unityObjectsMap;
            if(map==null)return;
            int restored=0,unresolved=0;
            foreach(var material in RefreshMaterials())
            {
                if(material==null||material.shader==null||!material.name.StartsWith("Area batch (",StringComparison.Ordinal)
                    ||material.shader.name.IndexOf("AreaDecalShader",StringComparison.Ordinal)<0||!material.HasProperty("_BaseColorMap"))continue;
                if(!_vanilla.IsTargetAreaMaterial(material))continue;
                var current=material.GetTexture("_BaseColorMap");
                if(current==null||!SurfaceRestorePolicy.IsCurbsideTexture(current.name)||_patches.ContainsKey((material,"_BaseColorMap")))continue;
                bool hasOriginal=_vanilla.TryGetAreaOriginal(material,out var original);
                if(!SurfaceRestorePolicy.CanRecover(true,map.ContainsObject(material),map.ContainsObject(current),false,current.name,hasOriginal,current==original))
                {if(!hasOriginal)unresolved++;continue;}
                material.SetTexture("_BaseColorMap",original);restored++;
            }
            // One summary per explicit refresh, not automatic per-surface tracing.
            if(restored>0)Mod.Log.Info("Surface restoration recovered "+restored+" untracked Curbside area textures from prefab originals.");
            if(unresolved>0)Mod.Log.Warn("Surface restoration: "+unresolved+" Curbside area textures have no unambiguous loaded original; left intact rather than guessing.");
        }
        internal bool HasQuayBikePatch()
        {
            foreach(var patch in _patches.Values)if(patch.Role==2&&patch.Material!=null
                &&patch.Material.name=="Batch (BikePathPavement800cm_9abfd1a7cc766d58dea7d215fcfb149c)"
                &&HasOwnedSidewalkPatch(patch.Material))return true;
            return false;
        }
        internal bool HasOwnedSidewalkPatch(Material material)=>material!=null
            &&_patches.TryGetValue((material,"_BaseColorMap"),out var patch)
            &&patch.Role==2&&patch.Before!=null&&material.GetTexture("_BaseColorMap")==patch.Applied;
        internal Material CreateQuayNativeCopy(Material material)
        {
            if(!HasOwnedSidewalkPatch(material))return null;
            var copy=new Material(material){name="Curbside Quay Native ("+material.name+")",hideFlags=HideFlags.HideAndDontSave};
            try
            {
                foreach(var patch in _patches.Values)if(patch.Material==material&&material.GetTexture(patch.Property)==patch.Applied)
                    copy.SetTexture(patch.Property,patch.Before);
                foreach(var patch in _uvPatches.Values)if(patch.Material==material)
                {
                    if(patch.Scalar){if(material.GetFloat(patch.Property)==patch.AppliedFloat)copy.SetFloat(patch.Property,patch.BeforeFloat);}
                    else if(material.GetTextureScale(patch.Property)==patch.AppliedScale)copy.SetTextureScale(patch.Property,patch.BeforeScale);
                }
                return copy;
            }
            catch{UnityEngine.Object.Destroy(copy);throw;}
        }
        private bool ApplyProperty(Material material,string property,Texture2D replacement,int role)
        {
            if(material.shader!=null&&material.shader.name=="BH/NetCompositionMeshLitShader"
                &&(GlobalSurfacePolicy.ProtectedWaterfront(material.name)||GlobalSurfacePolicy.ProtectedBicyclePath(material.name)))return false;
            if(!material.HasProperty(property))return false;
            bool found=_patches.TryGetValue((material,property),out var patch);
            if(found)return material.GetTexture(property)==patch.Applied;
            var original=material.GetTexture(property);
            if(!_vanilla.Allows(material,property,original))return false;
            // Shared native parking/alley atlases include curb and sidewalk bands.
            // Leave the whole affected material native until a region-preserving
            // replacement is validated; never flatten it to asphalt or concrete.
            if(material.shader!=null&&material.shader.name=="BH/NetCompositionMeshLitShader"&&material.HasProperty("_BaseColorMap"))
            {
                var atlas=material.GetTexture("_BaseColorMap");
                if(atlas!=null&&NetworkTextureScope.SharedParkingAtlas(atlas.name,atlas.width,atlas.height))return false;
            }
            if (material.shader != null && SidewalkRepeatPolicy.NeedsBake(material.shader.name, role))
            {
                replacement = RepeatedSidewalk(replacement);
                if (replacement == null) return false;
            }
            _everApplied=true;material.SetTexture(property,replacement);
            if(Mod.Settings.VerboseLogging)Mod.Log.Info("Global surface target: "+material.name+" property="+property+" texture="+replacement.width+"x"+replacement.height);
            _patches[(material,property)]=new Patch{Material=material,Property=property,Role=role,Before=original,Applied=replacement};return true;
        }
        private Texture2D RepeatedSidewalk(Texture2D source)
        {
            int repeats = SidewalkRepeatPolicy.Repeats(Mod.Settings.SidewalkSurfaceTiling);
            if (repeats == 1) return source;
            string key = "sidewalk-repeat|" + source.GetInstanceID() + "|" + repeats;
            if (_textures.TryGetValue(key, out var cached) && cached != null) return cached;
            if (_repeatFailures.Contains(key)) return null;
            try
            {
                if (!SurfaceUpgradePolicy.FitsBudget(source.width, source.height, _bytes))
                    throw new InvalidOperationException("Texture cache budget reached.");
                var result = SidewalkRepeatTexture.Create(source, repeats);
                if (result == null) throw new InvalidOperationException("GPU texture copying is unavailable.");
                _textures[key] = result;
                _bytes += SidewalkRepeatPolicy.Bytes(result.width, result.height);
                return result;
            }
            catch (Exception error)
            {
                _repeatFailures.Add(key);
                string message = "Sidewalk repeats: " + error.Message + " Native texture retained.";
                _loadErrors.Add(message);
                Mod.Log.Warn(message);
                return null;
            }
        }
        private void ReleaseUnusedTextures()
        {
            // Explicit refresh only, after owned material properties were restored.
            // Keep any cached image still referenced by a live material (including another mod).
            var selected=new HashSet<string>();
            foreach(var value in new[]{Mod.Settings.GlobalRoadTexture,Mod.Settings.GlobalSidewalkTexture})try{string path=SurfaceTextureCatalog.Resolve(value??"");if(string.IsNullOrWhiteSpace(path))continue;var file=new FileInfo(Path.GetFullPath(path.Trim().Trim('"')));if(file.Exists)selected.Add(file.FullName+"|"+file.Length+"|"+file.LastWriteTimeUtc.Ticks);}catch(Exception){/* Load reports the invalid selection below. */}
            var candidates = new List<string>();
            foreach (var pair in _textures)
                if (pair.Value == null || !selected.Contains(pair.Key)) candidates.Add(pair.Key);
            // There is no possible release when every live key is selected.
            // Keep accounting exact without enumerating unrelated materials.
            if (candidates.Count == 0) { RecountTextures(); return; }
            var retained = ReferencedRefreshTextures();
            var stale = new List<string>();
            foreach (var key in candidates)
                if (_textures[key] == null || !retained.Contains(_textures[key])) stale.Add(key);
            foreach(var key in stale){var texture=_textures[key];if(texture!=null){_bytes-=(long)texture.width*texture.height*16/3;UnityEngine.Object.Destroy(texture);}_textures.Remove(key);}
            _bytes=0;foreach(var texture in _textures.Values)if(texture!=null)_bytes+=(long)texture.width*texture.height*16/3;
        }
        private void RecountTextures()
        {
            _bytes = 0;
            foreach (var texture in _textures.Values)
                if (texture != null) _bytes += (long)texture.width * texture.height * 16 / 3;
        }
        private HashSet<Texture> ReferencedRefreshTextures()
        {
            var retained = new HashSet<Texture>();
            foreach (var material in RefreshMaterials())
                if (material != null && material.shader != null)
                    foreach (var property in material.GetTexturePropertyNames())
                    {
                        var texture = material.GetTexture(property);
                        if (texture != null) retained.Add(texture);
                    }
            return retained;
        }
        private static HashSet<Texture> ReferencedTextures()
        {
            var retained=new HashSet<Texture>();
            foreach(var material in Resources.FindObjectsOfTypeAll<Material>())if(material!=null&&material.shader!=null)
                foreach(var property in material.GetTexturePropertyNames()){var texture=material.GetTexture(property);if(texture!=null)retained.Add(texture);}
            return retained;
        }
        private void RefreshTextures()
        {
            var settings=Mod.Settings;_roadTexture=_walkTexture=null;_loadErrors.Clear();_repeatFailures.Clear();ReleaseUnusedTextures();
            Mod.Log.Info("Global surface selection: road="+(string.IsNullOrWhiteSpace(settings.GlobalRoadTexture)?"Vanilla":Path.GetFileName(settings.GlobalRoadTexture))+" sidewalk="+(string.IsNullOrWhiteSpace(settings.GlobalSidewalkTexture)?"Vanilla":Path.GetFileName(settings.GlobalSidewalkTexture)));
            try{_roadTexture=Load(settings.GlobalRoadTexture);}catch(Exception e){_loadErrors.Add("Road: "+e.Message);}
            try{_walkTexture=Load(settings.GlobalSidewalkTexture);}catch(Exception e){_loadErrors.Add("Sidewalk: "+e.Message);}
        }
        private void SetUv(Material material,string property,bool scalar,bool road)
        {
            if(!material.HasProperty(property))return;
            bool found=_uvPatches.TryGetValue((material,property),out var patch);
            _everApplied=true;
            if(!found){patch=new UvPatch{Material=material,Property=property,Scalar=scalar,Road=road};if(scalar)patch.BeforeFloat=material.GetFloat(property);else patch.BeforeScale=material.GetTextureScale(property);_uvPatches[(material,property)]=patch;}
            else if(scalar?material.GetFloat(property)!=patch.AppliedFloat:material.GetTextureScale(property)!=patch.AppliedScale)return; // Preserve a later third-party UV edit.
            if(scalar){patch.AppliedFloat=Mod.Settings.RoadSurfaceUv;if(material.GetFloat(property)!=patch.AppliedFloat)material.SetFloat(property,patch.AppliedFloat);}
            else{patch.AppliedScale=patch.BeforeScale*(patch.Road?Mod.Settings.RoadSurfaceUv/.16f:Mod.Settings.SidewalkSurfaceTiling);if(material.GetTextureScale(property)!=patch.AppliedScale)material.SetTextureScale(property,patch.AppliedScale);}
        }
        private void PruneDestroyed()
        {
            List<(Material,string)> stale=null;
            foreach(var pair in _patches)if(pair.Value.Material==null){if(stale==null)stale=new List<(Material,string)>();stale.Add(pair.Key);}
            if(stale!=null){foreach(var key in stale)_patches.Remove(key);stale.Clear();}
            foreach(var pair in _uvPatches)if(pair.Value.Material==null){if(stale==null)stale=new List<(Material,string)>();stale.Add(pair.Key);}
            if(stale!=null)foreach(var key in stale)_uvPatches.Remove(key);
        }
        private void ApplyUv()
        {
            PruneDestroyed();
            foreach(var patch in _patches.Values)
            {
                if(patch.Role==5)continue; // Mixed atlas: never scale native curb/normal/mask UVs.
                // This shader has no texture-transform constants for these maps.
                // Repeats are baked into our colour image; retain native detail maps.
                if (patch.Material.shader != null && SidewalkRepeatPolicy.NeedsBake(patch.Material.shader.name, patch.Role)) continue;
                if(patch.Material.GetTexture(patch.Property)!=patch.Applied)continue;
                if(patch.Property=="_WorldspaceAlbedo")SetUv(patch.Material,"_WorldspaceUVScale",true,true);
                else foreach(var property in new[]{"_BaseColorMap","_NormalMap","_MaskMap"})SetUv(patch.Material,property,false,patch.Role==1);
            }
        }
        internal void RecordNetworkSnapshot()
        {
            RecordPavementSnapshot();
            Mod.Log.Info(World.GetExistingSystemManaged<QuayBikeMaterialSystem>()?.Status??"Quay bike isolation system unavailable.");
            int samples=0,total=0;
            _vanilla.Begin(World.GetExistingSystemManaged<Game.Rendering.ManagedBatchSystem>());
            try
            {
                foreach(var material in Resources.FindObjectsOfTypeAll<Material>())
                {
                    if(material==null||material.shader==null||!material.name.StartsWith("Batch (",StringComparison.Ordinal) )continue;
                    // A snapshot budget must apply to network materials, not unrelated buildings/vehicles.
                    if(material.shader.name!="BH/NetCompositionMeshLitShader")continue;
                    total++;if(samples>=32)continue;samples++;
                    int kind=GlobalSurfacePolicy.Kind(material.name,material.shader.name);
                    bool road=material.HasProperty("_WorldspaceAlbedo"),walk=material.HasProperty("_BaseColorMap");
                    bool roadTracked=_patches.ContainsKey((material,"_WorldspaceAlbedo")),walkTracked=_patches.ContainsKey((material,"_BaseColorMap"));
                    bool roadAllowed=road&&_vanilla.Allows(material,"_WorldspaceAlbedo",material.GetTexture("_WorldspaceAlbedo"));
                    bool walkAllowed=walk&&_vanilla.Allows(material,"_BaseColorMap",material.GetTexture("_BaseColorMap"));
                    Texture Original(string property){return _patches.TryGetValue((material,property),out var saved)?saved.Before:material.HasProperty(property)?material.GetTexture(property):null;}
                    string Describe(Texture texture)=>texture==null?"none":texture.name+" ["+texture.width+"x"+texture.height+"]";
                    var before=Original("_BaseColorMap");
                    string Uv(string property)=>material.HasProperty(property)?material.GetTextureScale(property)+" offset="+material.GetTextureOffset(property):"none";
                    bool guarded=before!=null&&NetworkTextureScope.SharedParkingAtlas(before.name,before.width,before.height);
                    Mod.Log.Info("Network mapping snapshot: material="+material.name+" sharedParkingGuard="+guarded+" normal="+Describe(material.HasProperty("_NormalMap")?material.GetTexture("_NormalMap"):null)+" mask="+Describe(material.HasProperty("_MaskMap")?material.GetTexture("_MaskMap"):null)+" normalUv="+Uv("_NormalMap")+" maskUv="+Uv("_MaskMap")+" keywords="+string.Join(",",material.shaderKeywords));
                    Mod.Log.Info("Network atlas snapshot: material="+material.name+" originalBase="+Describe(before)+" currentBase="+Describe(walk?material.GetTexture("_BaseColorMap"):null)+" originalRoad="+Describe(Original("_WorldspaceAlbedo"))+" baseUv="+(walk?material.GetTextureScale("_BaseColorMap").ToString():"none")+" baseOffset="+(walk?material.GetTextureOffset("_BaseColorMap").ToString():"none"));
                    Mod.Log.Info("Network texture snapshot: material="+material.name+" shader="+material.shader.name+" role="+kind+" roadProperty="+road+" roadTracked="+roadTracked+" roadOriginalVerified="+roadAllowed+" sidewalkProperty="+walk+" sidewalkTracked="+walkTracked+" sidewalkOriginalVerified="+walkAllowed);
                }
                Mod.Log.Info("Network texture snapshot: sampled="+samples+" total="+total+" discoveryPending="+_discover+" refreshPending="+_refresh+" masterDisabled="+Mod.Settings.DisableTextureReplacement);
            }
            finally{_vanilla.End();}
        }
        private void RecordPavementSnapshot()
        {
            RefreshAreaCatalog();
            var prefabs=World.GetExistingSystemManaged<Game.Prefabs.PrefabSystem>();
            if(prefabs==null)return;
            var renderer=World.GetExistingSystemManaged<Game.Rendering.AreaBatchSystem>();
            foreach(var prefab in PavementPrefabs(prefabs))
                {
                    if(!prefabs.TryGetEntity(prefab,out var entity)||!EntityManager.HasComponent<Game.Prefabs.RenderedAreaData>(entity))continue;
                    int index=EntityManager.GetComponentData<Game.Prefabs.RenderedAreaData>(entity).m_BatchIndex;
                    var material=NativeAreaMaterials.Read(renderer,index);
                    bool hasBase=material!=null&&material.HasProperty("_BaseColorMap");
                    var current=hasBase?material.GetTexture("_BaseColorMap"):null;
                    bool tracked=hasBase&&_patches.ContainsKey((material,"_BaseColorMap"));
                    Mod.Log.Info("Pavement target snapshot: prefab="+prefab.name+" builtin="+prefab.isBuiltin
                        +" batch="+index+" adapter="+NativeAreaMaterials.Supported+" material="+(material!=null?material.name:"none")
                        +" bound="+_vanilla.IsTargetAreaMaterial(material)+" eligible="+(hasBase&&_vanilla.Allows(material,"_BaseColorMap",current))
                        +" tracked="+tracked+" texture="+(current!=null?current.name:"none")+" enabled="+Mod.Settings.SurfaceTexturesOnAssets);
                }
        }
        // The 1.7 shared road keeps its sidewalk native unless that slot still
        // holds the exact native sidewalk texture (vanilla origin is checked again
        // in ApplyProperty). Other materials keep their existing rules.
        private bool SidewalkSource(Material material)
        {
            if(!GlobalSurfacePolicy.IsSharedRoad17(material.name))return true;
            var original=_patches.TryGetValue((material,"_BaseColorMap"),out var patch)?patch.Before
                :material.HasProperty("_BaseColorMap")?material.GetTexture("_BaseColorMap"):null;
            return original!=null&&GlobalSurfacePolicy.SharedRoad17SidewalkSource(original.name);
        }
        private string _lastReport,_lastUnmatched;
        private bool ApplyParkingAtlas(Material material,out bool roadApplied,out bool walkApplied)
        {
            roadApplied=walkApplied=false;
            if(GlobalSurfacePolicy.ProtectedWaterfront(material.name))return false;
            const string property="_BaseColorMap";
            if(material.shader.name!="BH/NetCompositionMeshLitShader"||!material.name.StartsWith("Batch (",StringComparison.Ordinal)||!material.HasProperty(property))return false;
            bool tracked=_patches.TryGetValue((material,property),out var patch);
            var original=tracked?patch.Before:material.GetTexture(property);
            if(original==null||!NetworkTextureScope.SharedParkingAtlas(original.name,original.width,original.height))return false;
            if(tracked)
            {
                if(patch.Role==5&&material.GetTexture(property)==patch.Applied){roadApplied=_roadTexture!=null;walkApplied=_walkTexture!=null;}
                return true; // A later competing edit is never overwritten.
            }
            if(!_vanilla.Allows(material,property,original))return true;
            string key="parking-atlas|"+original.GetInstanceID()+"|"+(_roadTexture==null?0:_roadTexture.GetInstanceID())+"|"+(_walkTexture==null?0:_walkTexture.GetInstanceID())+"|"+Mod.Settings.RoadSurfaceUv.ToString("R",System.Globalization.CultureInfo.InvariantCulture)+"|"+Mod.Settings.SidewalkSurfaceTiling.ToString("R",System.Globalization.CultureInfo.InvariantCulture);
            if(!_textures.TryGetValue(key,out var replacement)||replacement==null)
            {
                if(!SurfaceUpgradePolicy.FitsBudget(ParkingAtlasPolicy.Size,ParkingAtlasPolicy.Size,_bytes))return true;
                try{replacement=ParkingAtlas.Compose(original,_roadTexture,_walkTexture,Mod.Settings.RoadSurfaceUv,Mod.Settings.SidewalkSurfaceTiling);}
                catch(Exception e){_loadErrors.Add("Parking atlas: "+e.Message);return true;}
                if(replacement==null)return true; // Unsupported graphics path stays native.
                _textures[key]=replacement;_bytes+=ParkingAtlasPolicy.Bytes;
            }
            _everApplied=true;material.SetTexture(property,replacement);
            _patches[(material,property)]=new Patch{Material=material,Property=property,Role=5,Before=original,Applied=replacement};
            roadApplied=_roadTexture!=null;walkApplied=_walkTexture!=null;return true;
        }
        private IEnumerable<Material> WithTargetAreas(IEnumerable<Material> materials)
        {
            var seen=new HashSet<Material>();
            foreach(var material in materials)if(material!=null&&seen.Add(material))yield return material;
            foreach(var material in _vanilla.AreaMaterials)if(material!=null&&seen.Add(material))yield return material;
        }
        private void Apply(bool discovery=false)
        {
            if(discovery&&Mod.Settings.SurfaceTexturesOnAssets)RefreshAreaCatalog();
            var road=_roadTexture;var walk=_walkTexture;var errors=_loadErrors;
            if(road==null&&walk==null){Status="Global surfaces: Vanilla. "+string.Join(" ",errors);Mod.Log.Info(Status);return;}
            int roads=0,walks=0;var candidates=new List<string>();
            _vanilla.Begin(World.GetExistingSystemManaged<Game.Rendering.ManagedBatchSystem>());
            try{
            // Ordinary network rediscovery reuses the renderer's managed material
            // catalog. Full Unity-object discovery remains initial/explicit or
            // experimental-area work; no periodic whole-object scan is added.
            IEnumerable<Material> materials=discovery&&_vanilla.HasBatchMaterials
                ?_vanilla.BatchMaterials:RefreshMaterials();
            if(Mod.Settings.SurfaceTexturesOnAssets)materials=WithTargetAreas(materials);
            foreach(var material in materials)
            {
                if(material==null||material.shader==null)continue;
                if(material.shader.name=="BH/NetCompositionMeshLitShader"&&GlobalSurfacePolicy.ProtectedWaterfront(material.name))continue;
                if(ApplyParkingAtlas(material,out bool parkingRoad,out bool parkingWalk)){if(parkingRoad)roads++;if(parkingWalk)walks++;continue;}
                int kind=material.name.StartsWith("Batch (",StringComparison.Ordinal)?GlobalSurfacePolicy.Kind(material.name,material.shader.name):0;
                if(kind==0&&Mod.Settings.SurfaceTexturesOnAssets)kind=GlobalSurfacePolicy.AssetKind(material.name,material.shader.name);
                if(kind==0)continue;
                bool roadApplied=false,walkApplied=false;
                if((kind==1||kind==3)&&road!=null)roadApplied=ApplyProperty(material,"_WorldspaceAlbedo",road,1);
                if(kind==4&&road!=null)roadApplied=ApplyProperty(material,"_BaseColorMap",road,1);
                if((kind==2||kind==3)&&walk!=null&&SidewalkSource(material))walkApplied=ApplyProperty(material,"_BaseColorMap",walk,2);
                if(roadApplied)roads++;if(walkApplied)walks++;
                if(!roadApplied&&!walkApplied&&candidates.Count<12)candidates.Add(material.shader.name.IndexOf("AreaDecalShader",StringComparison.Ordinal)>=0
                    ?material.name+" ["+_vanilla.DescribeArea(material,material.HasProperty("_BaseColorMap")?material.GetTexture("_BaseColorMap"):null)+"]":material.name);
            }
            }finally{_vanilla.End();}
            ApplyUv();
            _appliedSidewalkRepeats = SidewalkRepeatPolicy.Repeats(Mod.Settings.SidewalkSurfaceTiling);
            Status="Global surfaces: "+roads+" road and "+walks+" sidewalk material(s). Cache "+_textures.Count+" textures, "+(_bytes/1048576)+" MiB estimate (GPU/native overhead extra). "+string.Join(" ",errors);if(Status!=_lastReport){_lastReport=Status;Mod.Log.Info(Status);}
            string unmatched=(road!=null&&roads==0||walk!=null&&walks==0)&&candidates.Count>0?"Global surface unmatched network materials: "+string.Join(", ",candidates):null;
            // Area reasons advance as pavement verification completes; log each once.
            if(unmatched!=null&&unmatched!=_lastUnmatched)Mod.Log.Warn(unmatched);_lastUnmatched=unmatched;
        }
        private readonly ErrorRecovery _recovery = new ErrorRecovery();
        protected override void OnGamePreload(Purpose purpose,GameMode mode){ _recovery.Reset(this, () => { Restore(true);_vanilla.Clear();_active=false;_disabledRestored=false;_refresh=true;_discover=false; }); base.OnGamePreload(purpose,mode); }
        protected override void OnGameLoadingComplete(Purpose purpose,GameMode mode){base.OnGameLoadingComplete(purpose,mode);_active=(mode&GameMode.GameOrEditor)!=GameMode.None;_refresh=true;}
        protected override void OnUpdate()
        {
            long started=ModDiagnostics.RuntimeCosts.Begin();
            try{UpdateMeasured();}finally{ModDiagnostics.RuntimeCosts.End("GlobalSurfaceMaterialSystem",started);}
        }
        private bool _disabledRestored;
        // Process-wide: set before Curbside first writes a texture or UV value to
        // any material. Later cities may still show leftovers, so never reset.
        private static bool _everApplied;
        private void UpdateMeasured()
        {
            if(!_active||Mod.Settings==null||Mod.Saving)return;
            if(Mod.Settings.DisableTextureReplacement)
            {
                // Nothing to undo if no Curbside texture or UV value has reached a
                // material in this process: skip the whole-material sweeps.
                if(!_disabledRestored&&(_everApplied||_textures.Count>0||_patches.Count>0||_uvPatches.Count>0))
                {World.GetExistingSystemManaged<QuayBikeMaterialSystem>()?.Restore();_vanilla.RefreshCatalog();RefreshAreaCatalog();RecoverUntrackedAreas();Restore(true);}
                _disabledRestored=true;
                _refresh=true;_discover=false;_uvRefresh=false;return;
            }
            _disabledRestored=false;
            if(_refresh)
            {
                _refresh=false;_discover=false;_uvRefresh=false;
                _vanilla.RefreshCatalog();RefreshAreaCatalog();
                // One managed-object snapshot for this synchronous refresh only.
                // No borrowed native views or cross-frame material snapshot.
                refreshMaterials = Resources.FindObjectsOfTypeAll<Material>();
                try
                {
                    RecoverUntrackedAreas();Restore(false);RefreshTextures();Apply();
                    World.GetExistingSystemManaged<QuayBikeMaterialSystem>()?.RequestRefresh();
                }
                finally { refreshMaterials = null; }
                // Reuse the existing deferred discovery pass after the native
                // renderer's initial texture load; no retry loop or new system.
                if(Mod.Settings.SurfaceTexturesOnAssets)NotifyRenderActivity();
            }
            else if(_uvRefresh)
            {
                bool mixed=false;foreach(var patch in _patches.Values)if(patch.Role==5){mixed=true;break;}
                bool rebake = mixed || (_walkTexture != null && _appliedSidewalkRepeats != SidewalkRepeatPolicy.Repeats(Mod.Settings.SidewalkSurfaceTiling));
                if(rebake&&_seenUvRevision!=_uvRevision){_seenUvRevision=_uvRevision;_uvQuietUntil=UnityEngine.Time.realtimeSinceStartup+.25f;return;}
                if(rebake&&UnityEngine.Time.realtimeSinceStartup<_uvQuietUntil)return;
                _uvRefresh=false;
                if(rebake)_refresh=true;else ApplyUv();
            }
            else if(_discover&&(UnityEngine.Time.realtimeSinceStartup>=_quietUntil||UnityEngine.Time.realtimeSinceStartup>=_discoverBy)){_discover=false;Apply(true);World.GetExistingSystemManaged<QuayBikeMaterialSystem>()?.RequestRefresh();}
        }
        protected override void OnDestroy(){Restore(true);_vanilla.Clear();base.OnDestroy();}
    }
}


