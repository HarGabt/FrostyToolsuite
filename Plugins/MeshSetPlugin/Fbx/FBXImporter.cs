using Frosty.Core;
using Frosty.Core.Windows;
using FrostySdk;
using FrostySdk.Ebx;
using FrostySdk.Interfaces;
using FrostySdk.IO;
using FrostySdk.Managers.Entries;
using MeshSetPlugin.Fbx;
using MeshSetPlugin.Resources;
using SharpDX;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;

namespace MeshSetPlugin
{
    #region -- Importer Exceptions --
    public class FBXImportInvalidLodCountException : Exception
    {
        public FBXImportInvalidLodCountException(int foundCount, int expectedCount)
            : base(string.Format("There was a mismatch in the amount of LODs defined in the imported file and existing mesh. Found {0}, Expected {1}. Make sure you follow the format of [section]:lod[index]", foundCount, expectedCount))
        {
        }
    }
    public class FBXImportInvalidSectionCountException : Exception
    {
        public FBXImportInvalidSectionCountException(int lodLevel)
            : base(string.Format("There was a mismatch in the amount of sections defined in the imported file for lod level {0} and existing mesh", lodLevel))
        {
        }
    }
    public class FBXImportInvalidMeshTypeException : Exception
    {
        public FBXImportInvalidMeshTypeException()
            : base(string.Format("Only rigid, skinned and composite meshes are supported at this time"))
        {
        }
    }
    public class FBXImportMissingUvsException : Exception
    {
        public FBXImportMissingUvsException()
            : base(string.Format("Mesh must be exported with at least one UV channel"))
        {
        }
    }
    public class FBXImportMissingTangentsException : Exception
    {
        public FBXImportMissingTangentsException()
            : base(string.Format("Mesh must be exported with tangents/binormals"))
        {
        }
    }
    public class FBXImportUnimplementDataTypeException : Exception
    {
        public FBXImportUnimplementDataTypeException(VertexElementUsage usage)
            : base(string.Format("Mesh contains an unimplemented vertex data type '" + usage.ToString() + "'"))
        {
        }
    }
    public class FBXImportNoMeshesFoundException : Exception
    {
        public FBXImportNoMeshesFoundException(int lodLevel)
            : base(string.Format("Import file must contain at least one mesh at lod level " + lodLevel))
        {
        }
    }
    public class FBXImportWeightsThresholdException : Exception
    {
        public FBXImportWeightsThresholdException()
            : base(string.Format("Weights for any given vertex can not be below 0.002"))
        {
        }
    }
    public class FBXImportLodsVertexGroupException : Exception
    {
        public FBXImportLodsVertexGroupException()
            : base(string.Format("(LOD 1 - 5) Vertex groups must be limited to eight for any given vertex. Blender: Object > Clean-Up > Limit Total Vertex Groups > Limit > 8"))
        {
        }
    }
    public class FBXImportVertexGroupException : Exception
    {
        public FBXImportVertexGroupException()
            : base(string.Format("(LOD 0) Vertex groups must be limited to eight for any given vertex. Blender: Object > Clean-Up > Limit Total Vertex Groups > Limit > 8"))
        {
        }
    }

    public class FBXImportMissingWeightException : Exception
    {
        public FBXImportMissingWeightException(string sectionName)
            : base(string.Format("Encountered face on imported object {0} without any bone assigned. Make sure your model is fully skinned", sectionName))
        {
        }
    }

    public class FBXImportNotTriangulatedException : Exception
    {
        public FBXImportNotTriangulatedException(string sectionName)
            : base(string.Format("Encountered face that wasn't triangulated on imported object {0}. Make sure to triangulate your mesh before importing!", sectionName))
        {
        }
    }

    public class FBXImportMissingWeightsException : Exception
    {
        public FBXImportMissingWeightsException()
            : base(string.Format("Mesh must be exported with valid weights"))
        {
        }
    }
    public class FBXImportMissingPartsException : Exception
    {
        public FBXImportMissingPartsException()
            : base(string.Format("Composite mesh was imported from a file without any skin clusters. Composite meshes are skinned to their own parts, so the file must contain the part nodes exported by Frosty Editor"))
        {
        }
    }
    #endregion

    public class FBXImporter
    {
        public float Scale { get; set; } = 1.0f;
        public int XAxis { get; set; } = 0;
        public int YAxis { get; set; } = 1;
        public int ZAxis { get; set; } = 2;
        public float FlipZ { get; set; } = 1.0f;

        private MeshSet m_meshSet;
        private List<ShaderBlockDepot> m_shaderBlockDepots;
        private ResAssetEntry m_resEntry;
        private ILogger m_logger;
        private FrostyMeshImportSettings m_settings;

        // composite meshes skin their sections to the parts stored in the mesh itself, so the
        // parts are collected from the skin clusters instead of being taken from a skeleton
        private readonly List<LinearTransform> m_compositeParts = new List<LinearTransform>();

        public FBXImporter(ILogger inLogger)
        {
            m_logger = inLogger;
        }

        public void ImportFBX(string filename, MeshSet inMeshSet, EbxAsset asset, EbxAssetEntry entry, FrostyMeshImportSettings inSettings, FrostyTaskWindow task)
        {
            ulong resRid = ((dynamic)asset.RootObject).MeshSetResource;
            m_resEntry = App.AssetManager.GetResEntry(resRid);

            m_settings = inSettings;
            m_meshSet = inMeshSet;

            m_shaderBlockDepots = new List<ShaderBlockDepot>();
            if (ProfilesLibrary.IsLoaded(ProfileVersion.StarWarsBattlefrontII, ProfileVersion.DeadSpace))
            {
                // collect every shader block depot that is used by this mesh
                string path = "/" + entry.Filename.ToLower();
                foreach (ResAssetEntry sbeEntry in App.AssetManager.EnumerateRes(resType: (uint)ResourceType.ShaderBlockDepot))
                {
                    if (sbeEntry.Name.Contains(path))
                    {
                        m_shaderBlockDepots.Add(App.AssetManager.GetResAs<ShaderBlockDepot>(sbeEntry));
                    }
                }
            }

            if (m_meshSet.Type != MeshType.MeshType_Rigid && m_meshSet.Type != MeshType.MeshType_Skinned
                && m_meshSet.Type != MeshType.MeshType_Composite)
            {
                throw new FBXImportInvalidMeshTypeException();
            }

            // @hack
            entry.LinkedAssets.Clear();
            m_resEntry.LinkedAssets.Clear();

            using (FbxManager manager = new FbxManager())
            {
                FbxIOSettings fbxSettings = new FbxIOSettings(manager, FbxIOSettings.IOSROOT);
                manager.SetIOSettings(fbxSettings);

                FbxScene scene = new FbxScene(manager, "");
                LoadScene(manager, scene, filename);

                List<FbxNode>[] lodNodes = new List<FbxNode>[7];
                int lodCount = 0;

                // look nodes
                foreach (FbxNode child in scene.RootNode.Children)
                {
                    string nodeName = child.Name.ToLower();
                    if (nodeName.Contains("lod"))
                    {
                        if (nodeName.Contains(":"))
                        {
                            // flat hierarchy, contains section:lod names
                            nodeName = nodeName.Substring(nodeName.Length - 1);
                            int lodIndex = -1;

                            if (int.TryParse(nodeName, out lodIndex))
                            {
                                if (lodNodes[lodIndex] == null)
                                {
                                    lodNodes[lodIndex] = new List<FbxNode>();
                                    lodCount++;
                                }
                                lodNodes[lodIndex].Add(child);
                            }
                        }
                        else
                        {
                            // standard hierarchy
                            nodeName = nodeName.Substring(nodeName.Length - 1);
                            int lodIndex = -1;

                            if (int.TryParse(nodeName, out lodIndex))
                            {
                                if (lodNodes[lodIndex] == null)
                                {
                                    lodNodes[lodIndex] = new List<FbxNode>();
                                    lodCount++;
                                }
                                lodNodes[lodIndex].AddRange(child.Children);
                            }
                        }
                    }
                }

                // report what was actually found so a partially matched file can be told apart
                // from a file that has no nodes for a lod at all
                string lodSummary = string.Join(", ", Enumerable.Range(0, lodNodes.Length)
                    .Where(i => lodNodes[i] != null && lodNodes[i].Count > 0)
                    .Select(i => i + ":" + lodNodes[i].Count));
                m_logger.Log($"Found {lodCount} lods in the fbx ({lodSummary}), the mesh has {m_meshSet.Lods.Count} lods");

                if (lodCount < m_meshSet.Lods.Count)
                {
                    throw new FBXImportInvalidLodCountException(lodCount, m_meshSet.Lods.Count);
                }

                if (m_meshSet.Type == MeshType.MeshType_Composite)
                {
                    // composite parts are the skin targets of the imported sections
                    CollectCompositeParts(lodNodes);

                    if (m_compositeParts.Count == 0)
                    {
                        throw new FBXImportMissingPartsException();
                    }

                    // report how many parts were collected from each lod, because the exporter
                    // only creates bone nodes for lod0 and a mismatch would make the part indices
                    // of the other lods point past the end of the part list
                    List<string> partSummary = new List<string>();
                    for (int i = 0; i < lodNodes.Length; i++)
                    {
                        HashSet<int> partsInLod = new HashSet<int>();
                        if (lodNodes[i] != null)
                        {
                            foreach (FbxNode node in lodNodes[i])
                            {
                                FbxNodeAttribute attr = node.GetNodeAttribute(FbxNodeAttribute.EType.eMesh);
                                if (attr == null)
                                {
                                    continue;
                                }

                                FbxMesh fmesh = new FbxMesh(attr);
                                if (fmesh.GetDeformerCount(FbxDeformer.EDeformerType.eSkin) == 0)
                                {
                                    continue;
                                }

                                FbxSkin fskin = new FbxSkin(fmesh.GetDeformer(0, FbxDeformer.EDeformerType.eSkin));
                                foreach (FbxCluster cluster in fskin.Clusters)
                                {
                                    FbxNode bone = cluster.GetLink();
                                    if (bone == null)
                                    {
                                        continue;
                                    }

                                    int partIndex;
                                    if (TryParsePartIndex(bone.Name, out partIndex))
                                    {
                                        partsInLod.Add(partIndex);
                                    }
                                }
                            }
                        }

                        partSummary.Add($"lod{i}:{partsInLod.Count}");
                    }

                    m_logger?.Log($"Collected {m_compositeParts.Count} composite parts from the fbx ({string.Join(", ", partSummary)})");
                }

                // process each lod
                // a depth section exists in any lod, not just the first one: the vanilla asset may
                // carry the z-only section in a higher lod while lod0 has none, and checking only
                // lod0 would silently drop the depth data and break the motion blur on the model
                Dictionary<string, Guid> materialShaderMap = new Dictionary<string, Guid>();

                if (!m_settings.KillDepthSections && m_meshSet.Lods.Any(lod =>
                    lod.Sections.Any(s => lod.IsSectionInCategory(s, MeshSubsetCategory.MeshSubsetCategory_ZOnly) && string.IsNullOrEmpty(s.Name))))
                {
                    foreach (PointerRef matRef in ((dynamic)asset.RootObject).Materials)
                    {
                        string id = ((dynamic)matRef.Internal).__Id;
                        Guid matGuid = ((dynamic)matRef.Internal).Shader.Shader.External.FileGuid;

                        materialShaderMap[id] = matGuid;
                    }
                }

                // progress is an absolute 0..100 value, so it has to be derived from the lod index
                // instead of being accumulated: accumulating it made the bar reach 100 right after
                // the first lod and the import looked like it stopped there
                for (int i = 0; i < m_meshSet.Lods.Count; i++)
                {
                    double lodProgress = 100.0 * i / m_meshSet.Lods.Count;
                    double lodStep = 100.0 / m_meshSet.Lods.Count;

                    // the depth section is rebuilt straight from the imported section nodes, so the
                    // nodes are only collected here; merging them into a single mesh is expensive on
                    // large assets and the merged result is not used by the depth section anyway
                    List<FbxNode> shadowNodes = new List<FbxNode>();

                    if (lodNodes[i] == null || lodNodes[i].Count == 0)
                    {
                        // the imported file has no nodes for this lod, keep the vanilla data
                        m_logger.Log($"No fbx nodes for LOD {i}, keeping the vanilla section data");
                        continue;
                    }

                    if (!m_settings.KillDepthSections)
                    {
                        task.Update($"Creating depth section for LOD {i}", lodProgress);

                        // the shadow section needs a single mesh, so prefer the first shader group
                        // and fall back to every node of the lod when the material ids of the
                        // imported file do not match the vanilla ones
                        if (materialShaderMap.Count > 0 && !m_settings.SingleDepthSection)
                        {
                            Dictionary<Guid, List<FbxNode>> shaderGroups = new Dictionary<Guid, List<FbxNode>>();

                            foreach (FbxNode node in lodNodes[i])
                            {
                                string nodeName = node.Name;
                                if (nodeName.Contains(':'))
                                {
                                    nodeName = nodeName.Remove(nodeName.IndexOf(':'));
                                }

                                if (materialShaderMap.TryGetValue(nodeName, out Guid shaderGuid))
                                {
                                    if (!shaderGroups.ContainsKey(shaderGuid))
                                    {
                                        shaderGroups[shaderGuid] = new List<FbxNode>();
                                    }

                                    shaderGroups[shaderGuid].Add(node);
                                }
                            }

                            if (shaderGroups.Count > 0 && shaderGroups.Values.Sum(g => g.Count) == lodNodes[i].Count)
                            {
                                shadowNodes.AddRange(shaderGroups.Values.First());
                            }
                        }

                        if (shadowNodes.Count == 0)
                        {
                            shadowNodes.AddRange(lodNodes[i]);
                        }
                    }

                    task.Update($"Processing LOD {i}", lodProgress + lodStep * 0.5);
                    ProcessLod(lodNodes[i], i, shadowNodes);
                }

                task.Update("Writing resource", 99);
            }

            m_meshSet.FullName = m_resEntry.Name;

            if (m_meshSet.Type == MeshType.MeshType_Composite)
            {
                SaveCompositeParts();

                // composite meshes need EnlightenType set to Dynamic for correct in-game rendering
                ((dynamic)asset.RootObject).EnlightenType = 0; // EnlightenType_Dynamic
            }

            // modify resource
            App.AssetManager.ModifyRes(resRid, m_meshSet);
            entry.LinkAsset(m_resEntry);
        }

        /// <summary>
        /// Collects the composite parts from the skin clusters of every imported section.
        /// Frosty Editor exports composite parts as bone nodes named PART_n, so the part index is
        /// taken from the node name and the section-to-part mapping is rebuilt from the clusters.
        /// The transforms are read here because the scene is rewritten later on and the node
        /// handles must not be kept around past this point.
        /// </summary>
        private void CollectCompositeParts(List<FbxNode>[] lodNodes)
        {
            foreach (List<FbxNode> nodes in lodNodes)
            {
                if (nodes == null)
                {
                    continue;
                }

                foreach (FbxNode node in nodes)
                {
                    FbxNodeAttribute attr = node.GetNodeAttribute(FbxNodeAttribute.EType.eMesh);
                    if (attr == null)
                    {
                        continue;
                    }

                    FbxMesh fmesh = new FbxMesh(attr);
                    if (fmesh.GetDeformerCount(FbxDeformer.EDeformerType.eSkin) == 0)
                    {
                        continue;
                    }

                    FbxSkin fskin = new FbxSkin(fmesh.GetDeformer(0, FbxDeformer.EDeformerType.eSkin));
                    foreach (FbxCluster cluster in fskin.Clusters)
                    {
                        FbxNode bone = cluster.GetLink();
                        if (bone == null)
                        {
                            continue;
                        }

                        int partIndex;
                        if (!TryParsePartIndex(bone.Name, out partIndex))
                        {
                            continue;
                        }

                        while (m_compositeParts.Count <= partIndex)
                        {
                            // keep the slot so the remaining parts stay at their original indices
                            m_compositeParts.Add(new LinearTransform()
                            {
                                right = new Vec3() { x = 1.0f, y = 0.0f, z = 0.0f },
                                up = new Vec3() { x = 0.0f, y = 1.0f, z = 0.0f },
                                forward = new Vec3() { x = 0.0f, y = 0.0f, z = 1.0f },
                                trans = new Vec3() { x = 0.0f, y = 0.0f, z = 0.0f }
                            });
                        }

                        m_compositeParts[partIndex] = ToPartTransform(bone);
                    }
                }
            }
        }

        /// <summary>
        /// Converts a part node into the linear transform stored by the mesh, applying the same
        /// scale and z flip as the imported vertices.
        /// </summary>
        private LinearTransform ToPartTransform(FbxNode part)
        {
            Matrix matrix = new FbxMatrix(part.EvaluateGlobalTransform()).ToSharpDX();
            SharpDX.Vector3 translation = matrix.TranslationVector;

            return new LinearTransform()
            {
                right = new Vec3() { x = matrix.Right[0], y = matrix.Right[1], z = matrix.Right[2] },
                up = new Vec3() { x = matrix.Up[0], y = matrix.Up[1], z = matrix.Up[2] },
                forward = new Vec3() { x = matrix.Backward[0], y = matrix.Backward[1], z = matrix.Backward[2] },
                trans = new Vec3() { x = translation.X * Scale, y = translation.Y * Scale, z = translation.Z * FlipZ * Scale }
            };
        }

        private static bool TryParsePartIndex(string nodeName, out int partIndex)
        {
            partIndex = -1;

            if (string.IsNullOrEmpty(nodeName))
            {
                return false;
            }

            // flatten hierarchy names carry the lod suffix, so strip everything after the colon
            string name = nodeName;
            if (name.Contains(':'))
            {
                name = name.Substring(0, name.IndexOf(':'));
            }

            if (!name.StartsWith("PART_", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return int.TryParse(name.Substring(5), out partIndex) && partIndex >= 0;
        }

        /// <summary>
        /// Writes the collected composite parts back into the mesh: part transforms and the
        /// part count. Without this the imported mesh keeps the vanilla part layout while its
        /// vertices are already skinned to the new part order, which makes the model render
        /// with every part offset by the stale transform.
        /// </summary>
        private void SaveCompositeParts()
        {
            // for HasNewPartBoneLayout (NFS Unbound, FIFA 17+), the vanilla .res stores
            // partTransforms and partBoundingBoxes in the mesh header. We leave them
            // untouched because the game relies on their presence for rendering.
            // Update the BonePartCount to match the imported file.
            m_meshSet.BonePartCount = (uint)m_compositeParts.Count;

            // m_boneCount must stay 0 for composite meshes (vanilla stores boneCount=0)
            var boneCountField = typeof(MeshSet).GetField("m_boneCount", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (boneCountField != null)
            {
                boneCountField.SetValue(m_meshSet, (uint)0);
            }

            // fill m_boneIndices with identity indices (0..N-1) for each part
            // this is the per-part bone index list that the game reads for composite meshes
            var boneIndicesField = typeof(MeshSet).GetField("m_boneIndices", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (boneIndicesField != null)
            {
                var boneIndices = boneIndicesField.GetValue(m_meshSet) as List<ushort>;
                if (boneIndices != null)
                {
                    boneIndices.Clear();
                    for (ushort i = 0; i < m_compositeParts.Count; i++)
                    {
                        boneIndices.Add(i);
                    }
                }
            }

            // preserve the vanilla part bounding boxes: the game uses them for culling and
            // zeroed boxes make the model disappear or crash. The imported part count may
            // differ, so expand the list to the imported part count, reusing vanilla boxes
            // where available and appending empty boxes for the extra parts.
            MeshSetLod lod0Ref = m_meshSet.Lods[0];
            List<AxisAlignedBox> vanillaPartBoxes = new List<AxisAlignedBox>(lod0Ref.PartBoundingBoxes);

            List<AxisAlignedBox> partBoundingBoxes = new List<AxisAlignedBox>();
            for (int i = 0; i < m_compositeParts.Count; i++)
            {
                partBoundingBoxes.Add(i < vanillaPartBoxes.Count ? vanillaPartBoxes[i] : default(AxisAlignedBox));
            }

            foreach (MeshSetLod lod in m_meshSet.Lods)
            {
                lod.PartBoundingBoxes.Clear();
                lod.PartBoundingBoxes.AddRange(partBoundingBoxes);
            }

            // fill m_boneBoundingBoxes with the same part bounding boxes
            // this is the per-part bounding box list that the game reads for composite meshes
            var boneBoundingBoxesField = typeof(MeshSet).GetField("m_boneBoundingBoxes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (boneBoundingBoxesField != null)
            {
                var boneBoundingBoxes = boneBoundingBoxesField.GetValue(m_meshSet) as List<AxisAlignedBox>;
                if (boneBoundingBoxes != null)
                {
                    boneBoundingBoxes.Clear();
                    boneBoundingBoxes.AddRange(partBoundingBoxes);
                }
            }
        }

        /// <summary>
        /// Syncs the EBX Materials list to match the number of named (renderable) sections in the
        /// composite mesh. The game expects one material per renderable section, and a mismatch
        /// can cause a crash on load.
        /// </summary>
        private void SyncCompositeMaterials(EbxAsset asset, EbxAssetEntry entry)
        {
            try
            {
                dynamic root = asset.RootObject;
                dynamic materials = root.Materials;

                // count named sections in LOD 0 (sections with non-empty material names)
                int namedSectionCount = 0;
                foreach (MeshSetSection section in m_meshSet.Lods[0].Sections)
                {
                    if (section.Name != "")
                    {
                        namedSectionCount++;
                    }
                }

                int currentMaterialCount = materials.Count;
                if (namedSectionCount != currentMaterialCount)
                {
                    m_logger?.Log($"[Composite Import] Syncing materials: {currentMaterialCount} existing -> {namedSectionCount} needed");

                    // add materials if we need more (duplicate the last existing material's PointerRef)
                    while (materials.Count < namedSectionCount && materials.Count > 0)
                    {
                        dynamic templateMat = materials[materials.Count - 1].Internal;
                        Type matType = templateMat.GetType();
                        dynamic newMat = TypeLibrary.CreateObject(matType.Name);
                        if (newMat != null)
                        {
                            AssetClassGuid guid = new AssetClassGuid(Guid.NewGuid(), -1);
                            ((dynamic)newMat).SetInstanceGuid(guid);
                            newMat.Shader = templateMat.Shader;
                            asset.AddObject(newMat);
                            materials.Add(new PointerRef(newMat));
                        }
                        else
                        {
                            m_logger?.Log($"[Composite Import] WARNING: Failed to create material object of type '{matType.Name}'");
                            break;
                        }
                    }

                    // remove excess materials from the end
                    while (materials.Count > namedSectionCount)
                    {
                        materials.RemoveAt(materials.Count - 1);
                    }
                }
            }
            catch (Exception ex)
            {
                m_logger?.Log($"[Composite Import] WARNING: Material sync failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Syncs the ObjectBlueprint's StaticModelEntityData to match the imported composite mesh's
        /// part count. Updates Components, PartBoundingBoxes, runtime counts, and NetworkInfo.
        /// </summary>
        private void SyncBlueprintPartData(EbxAssetEntry meshEntry, MeshSet meshSet)
        {
            // blueprint path = mesh path with "_mesh" stripped
            string meshPath = meshEntry.Name;
            if (!meshPath.EndsWith("_mesh"))
            {
                return;
            }

            string blueprintPath = meshPath.Substring(0, meshPath.Length - 5);

            EbxAssetEntry bpEntry = App.AssetManager.GetEbxEntry(blueprintPath);
            if (bpEntry == null)
            {
                m_logger?.Log($"[Composite Import] No blueprint found at '{blueprintPath}'");
                return;
            }

            EbxAsset bpAsset = App.AssetManager.GetEbx(bpEntry);
            dynamic bpRoot = bpAsset.RootObject;

            // navigate to StaticModelEntityData
            dynamic entityData = null;
            if (bpRoot.GetType().Name == "ObjectBlueprint")
            {
                PointerRef objRef = bpRoot.Object;
                if (objRef.Type == PointerRefType.Internal)
                {
                    entityData = objRef.Internal;
                }
            }
            else if (bpRoot.GetType().Name == "StaticModelEntityData")
            {
                entityData = bpRoot;
            }

            if (entityData == null || entityData.GetType().Name != "StaticModelEntityData")
            {
                return;
            }

            int newPartCount = meshSet.Lods[0].PartCount;
            int currentPartCount = entityData.Components.Count;

            if (newPartCount == currentPartCount)
            {
                return;
            }

            m_logger?.Log($"[Composite Import] Syncing blueprint '{blueprintPath}': {currentPartCount} parts -> {newPartCount} parts");

            // step 1: resize Components and create/remove PartComponentData + HealthStateData
            dynamic components = entityData.Components;

            // add new parts if needed
            while (components.Count < newPartCount)
            {
                int partIdx = components.Count;

                // create HealthStateData
                dynamic healthState = TypeLibrary.CreateObject("HealthStateData");
                if (healthState != null)
                {
                    ((dynamic)healthState).SetInstanceGuid(new AssetClassGuid(Guid.NewGuid(), -1));
                    healthState.Health = 100.0f;
                    healthState.PartIndex = (uint)partIdx;
                    healthState.CopyDamageToBanger = true;
                    healthState.PhysicsEnabled = true;
                    healthState.Indestructable = false;
                    healthState.CanSupportOtherParts = true;
                    bpAsset.AddObject(healthState);
                }

                // create PartComponentData
                dynamic partComp = TypeLibrary.CreateObject("PartComponentData");
                if (partComp != null)
                {
                    ((dynamic)partComp).SetInstanceGuid(new AssetClassGuid(Guid.NewGuid(), -1));

                    // set transform to identity
                    dynamic transform = partComp.Transform;
                    transform.right.x = 1; transform.right.y = 0; transform.right.z = 0;
                    transform.up.x = 0; transform.up.y = 1; transform.up.z = 0;
                    transform.forward.x = 0; transform.forward.y = 0; transform.forward.z = 1;
                    transform.trans.x = 0; transform.trans.y = 0; transform.trans.z = 0;
                    partComp.Transform = transform;

                    partComp.ClientIndex = (byte)partIdx;
                    partComp.ServerIndex = (byte)partIdx;
                    partComp.Excluded = false;
                    partComp.IsSupported = false;
                    partComp.IsFragile = false;
                    partComp.IsNetworkable = false;
                    partComp.IsWindow = false;
                    partComp.AnimatePhysics = false;

                    if (healthState != null)
                    {
                        partComp.HealthStates.Add(new PointerRef(healthState));
                    }

                    bpAsset.AddObject(partComp);
                    components.Add(new PointerRef(partComp));
                }
            }

            // remove excess parts from the end
            while (components.Count > newPartCount)
            {
                components.RemoveAt(components.Count - 1);
            }

            // step 2: update PartBoundingBoxes from mesh LOD data
            MeshSetLod lod = meshSet.Lods[0];
            dynamic partBBoxes = entityData.PartBoundingBoxes;
            partBBoxes.Clear();
            for (int i = 0; i < lod.PartBoundingBoxes.Count && i < newPartCount; i++)
            {
                AxisAlignedBox srcBox = lod.PartBoundingBoxes[i];
                dynamic aabb = TypeLibrary.CreateObject("AxisAlignedBox");
                aabb.min.x = srcBox.min.x;
                aabb.min.y = srcBox.min.y;
                aabb.min.z = srcBox.min.z;
                aabb.max.x = srcBox.max.x;
                aabb.max.y = srcBox.max.y;
                aabb.max.z = srcBox.max.z;
                partBBoxes.Add(aabb);
            }

            // pad with empty boxes if AABBs < part count
            while (partBBoxes.Count < newPartCount)
            {
                dynamic aabb = TypeLibrary.CreateObject("AxisAlignedBox");
                partBBoxes.Add(aabb);
            }

            // step 3: update runtime counts
            entityData.ClientRuntimeComponentCount = (byte)newPartCount;
            entityData.ServerRuntimeComponentCount = (byte)newPartCount;
            entityData.ClientRuntimeTransformationCount = (byte)newPartCount;
            entityData.ServerRuntimeTransformationCount = (byte)newPartCount;

            // step 4: update NetworkInfo PartNetworkIdRanges
            try
            {
                dynamic networkInfo = entityData.NetworkInfo.Internal;
                if (networkInfo != null)
                {
                    dynamic partNetRanges = networkInfo.PartNetworkIdRanges;
                    // add new ranges
                    while (partNetRanges.Count < newPartCount)
                    {
                        dynamic range = TypeLibrary.CreateObject("IndexRange");
                        range.First = 0xFFFFFFFF;
                        range.Last = 0xFFFFFFFF;
                        partNetRanges.Add(range);
                    }
                    // remove excess
                    while (partNetRanges.Count > newPartCount)
                    {
                        partNetRanges.RemoveAt(partNetRanges.Count - 1);
                    }
                }
            }
            catch
            {
                // NetworkInfo may not exist on all blueprints
            }

            App.AssetManager.ModifyEbx(bpEntry.Name, bpAsset);
            m_logger?.Log($"[Composite Import] Blueprint synced: {newPartCount} parts, {partBBoxes.Count} bounding boxes");
        }

        private float CubeMapFaceID(float inX, float inY, float inZ)
        {
            if (Math.Abs(inZ) >= Math.Abs(inX) && Math.Abs(inZ) >= Math.Abs(inY))
            {
                return (inZ < 0.0f) ? 5.0f : 4.0f; // faceID
            }

            if (Math.Abs(inY) >= Math.Abs(inX))
            {
                return (inY < 0.0f) ? 3.0f : 2.0f; // faceID
            }

            return (inX < 0.0f) ? 1.0f : 0.0f; // faceID
        }

        private int FindGreatestComponent(Quaternion quat)
        {
            int xyzIndex = (int)(CubeMapFaceID(quat.X, quat.Y, quat.Z) * 0.5f);
            const int wIndex = 3;

            bool wBiggest = Math.Abs(quat.W) > Math.Max(Math.Abs(quat.X), Math.Max(Math.Abs(quat.Y), Math.Abs(quat.Z)));
            return (wBiggest) ? wIndex : xyzIndex;
        }

        private void LoadScene(FbxManager manager, FbxScene scene, string filename)
        {
            FbxManager.GetFileFormatVersion(out int major, out int minor, out int revision);

            using (FbxImporter importer = new FbxImporter(manager, ""))
            {
                if (!importer.Initialize(filename, -1, manager.GetIOSettings()))
                {
                    // unable to continue, most likely invalid file version
                    string errorString = importer.Status.ErrorString;
                    m_logger.Log(errorString);
                    return;
                }

                importer.GetFileVersion(out int fileMajor, out int fileMinor, out int fileRevision);

                if (importer.IsFBX())
                {
                    // try to import
                    bool status = importer.Import(scene);
                    if (!status)
                    {
                        // failed
                        m_logger.Log(importer.Status.ErrorString);
                        return;
                    }
                }
            }

            FbxDocumentInfo info = scene.SceneInfo;
        }

        private void ProcessLod(List<FbxNode> nodes, int lodIndex, List<FbxNode> shadowNodes)
        {
            MeshSetLod meshLod = m_meshSet.Lods[lodIndex];
            List<FbxNode> sectionNodes = new List<FbxNode>();

            foreach (FbxNode child in nodes)
            {
                FbxNodeAttribute attr = child.GetNodeAttribute(FbxNodeAttribute.EType.eMesh);
                if (attr != null)
                {
                    sectionNodes.Add(child);
                }
            }

            if (sectionNodes.Count == 0)
            {
                throw new FBXImportNoMeshesFoundException(lodIndex);
            }

            List<MeshSetSection> meshSections = new List<MeshSetSection>();
            List<MeshSetSection> depthSections = new List<MeshSetSection>();
            List<MeshSetSection> shadowSections = new List<MeshSetSection>();

            foreach (MeshSetSection meshSection in meshLod.Sections)
            {
                if (!string.IsNullOrEmpty(meshSection.Name))
                {
                    meshSections.Add(meshSection);
                }
                else
                {
                    // the z only and shadow flags are independent bits, so one section can carry both,
                    // and adding it to both lists made every depth section claim the same node list
                    // while the extra shadow sections were emptied, which broke the shadows
                    if (meshLod.IsSectionInCategory(meshSection, MeshSubsetCategory.MeshSubsetCategory_ZOnly))
                    {
                        depthSections.Add(meshSection);
                    }
                    else if (meshLod.IsSectionInCategory(meshSection, MeshSubsetCategory.MeshSubsetCategory_Shadow))
                    {
                        shadowSections.Add(meshSection);
                    }
                }
            }

            List<FbxNode> sectionNodeMapping = new List<FbxNode>();
            List<FbxNode> unclaimedNodes = new List<FbxNode>();
            List<FbxNode> allNodes = new List<FbxNode>();
            sectionNodeMapping.AddRange(new FbxNode[meshSections.Count]);

            // the nodes that carry a depth or shadow name, matched to the sections of that category
            List<FbxNode> depthNodeMapping = new List<FbxNode>();
            List<FbxNode> shadowNodeMapping = new List<FbxNode>();
            depthNodeMapping.AddRange(new FbxNode[depthSections.Count]);
            shadowNodeMapping.AddRange(new FbxNode[shadowSections.Count]);

            foreach (var node in sectionNodes)
            {
                string sectionName = node.Name;
                if (sectionName.Contains(':'))
                {
                    // remove the lod portion of the name
                    sectionName = sectionName.Remove(sectionName.IndexOf(':'));
                }

                // a node named by the exporter for a section that has no name of its own
                string categoryName = TryParseCategoryName(sectionName, out int categoryIndex);

                List<MeshSetSection> categorySections = null;
                List<FbxNode> categoryMapping = null;

                if (categoryName == "depth")
                {
                    categorySections = depthSections;
                    categoryMapping = depthNodeMapping;
                }
                else if (categoryName == "shadow")
                {
                    categorySections = shadowSections;
                    categoryMapping = shadowNodeMapping;
                }

                if (categoryMapping != null)
                {
                    if (categoryIndex < categoryMapping.Count && categoryMapping[categoryIndex] == null)
                    {
                        categoryMapping[categoryIndex] = node;
                    }

                    continue;
                }

                int idx = meshSections.FindIndex((a) => a.Name == sectionName);
                if (idx != -1 && sectionNodeMapping[idx] == null)
                {
                    sectionNodeMapping[idx] = node;
                }
                else
                {
                    unclaimedNodes.Add(node);
                }
            }

            // report how many category nodes were matched, so a parser regression can be told apart
            // from a file that simply carries no category names
            if (m_logger != null && (depthSections.Count != 0 || shadowSections.Count != 0))
            {
                m_logger.Log($"LOD {lodIndex} matched {depthNodeMapping.Count(n => n != null)}/{depthSections.Count} depth and {shadowNodeMapping.Count(n => n != null)}/{shadowSections.Count} shadow node(s)");
            }

            List<byte[]> sectionsVertices = new List<byte[]>();
            List<List<uint>> sectionsIndices = new List<List<uint>>();
            List<MeshSetSection> processedSections = new List<MeshSetSection>();
            uint vertexBufferSize = 0;
            uint totalIndices = 0;

            // clear out old bones
            meshLod.ClearBones();

            // process each mesh renderable section first
            for (int i = 0; i < sectionNodeMapping.Count; i++)
            {
                var node = sectionNodeMapping[i];
                int sectionIndex = meshLod.Sections.IndexOf(meshSections[i]);

                if (node == null)
                {
                    if (unclaimedNodes.Count > 0)
                    {
                        node = unclaimedNodes.First();
                        unclaimedNodes.RemoveAt(0);
                    }
                    else
                    {
                        // kill section
                        meshSections[i].VertexCount = 0;
                        meshSections[i].PrimitiveCount = 0;
                        meshSections[i].VertexOffset = 0;
                        meshSections[i].StartIndex = 0;
                        meshSections[i].SetPaddedStartIndex(0);
                        continue;
                    }
                }

                MemoryStream vertices = new MemoryStream();
                List<uint> indices = new List<uint>();

                ProcessSection(new FbxNode[] { node }, meshLod, sectionIndex, vertices, indices, vertexBufferSize, ref totalIndices);

                sectionsVertices.Add(vertices.ToArray());
                sectionsIndices.Add(indices);
                processedSections.Add(meshSections[i]);

                vertexBufferSize += (uint)vertices.Length;
                vertices.Dispose();

                allNodes.Add(node);
            }

            // report the non renderable sections of this lod, because every depth section is filled
            // from the same node list and the extra shadow sections are emptied, so a lod that holds
            // more than one of them cannot be rebuilt faithfully from the imported file
            if (depthSections.Count != 0 || shadowSections.Count != 0)
            {
                List<string> sectionSummary = new List<string>();
                foreach (MeshSetSection meshSection in depthSections)
                {
                    sectionSummary.Add($"depth verts:{meshSection.VertexCount}");
                }
                foreach (MeshSetSection meshSection in shadowSections)
                {
                    sectionSummary.Add($"shadow verts:{meshSection.VertexCount}");
                }

                m_logger.Log($"LOD {lodIndex} holds {depthSections.Count} depth and {shadowSections.Count} shadow section(s): {string.Join(", ", sectionSummary)}");
            }

            // depth sections
            for (int i = 0; i < depthSections.Count; i++)
            {
                int sectionIndex = meshLod.Sections.IndexOf(depthSections[i]);

                // prefer the node the exporter named for this very section, and fall back to every
                // node of the lod when the imported file carries no such name
                FbxNode[] depthNodes = depthNodeMapping[i] != null
                    ? new FbxNode[] { depthNodeMapping[i] }
                    : allNodes.ToArray();

                if (!m_settings.KillDepthSections && depthNodes.Length > 0)
                {
                    MemoryStream vertices = new MemoryStream();
                    List<uint> indices = new List<uint>();

                    ProcessSection(depthNodes, meshLod, sectionIndex, vertices, indices, vertexBufferSize, ref totalIndices, requireUvs: false);

                    sectionsVertices.Add(vertices.ToArray());
                    sectionsIndices.Add(indices);
                    processedSections.Add(depthSections[i]);

                    vertexBufferSize += (uint)vertices.Length;
                    vertices.Dispose();
                }
                else
                {
                    // kill section
                    depthSections[i].VertexCount = 0;
                    depthSections[i].PrimitiveCount = 0;
                    depthSections[i].VertexOffset = 0;
                    depthSections[i].StartIndex = 0;
                    depthSections[i].SetPaddedStartIndex(0);
                }
            }

            // shadow sections
            for (int i = 0; i < shadowSections.Count; i++)
            {
                int sectionIndex = meshLod.Sections.IndexOf(shadowSections[i]);

                // every shadow section gets the node the exporter named for it, so no section is
                // emptied and no section is filled with the geometry of another one
                FbxNode[] shadowSectionNodes = shadowNodeMapping[i] != null
                    ? new FbxNode[] { shadowNodeMapping[i] }
                    : (i == 0 ? shadowNodes.ToArray() : null);

                if (shadowSectionNodes != null && shadowSectionNodes.Length > 0)
                {
                    MemoryStream vertices = new MemoryStream();
                    List<uint> indices = new List<uint>();

                    ProcessSection(shadowSectionNodes, meshLod, sectionIndex, vertices, indices, vertexBufferSize, ref totalIndices, requireUvs: false);

                    sectionsVertices.Add(vertices.ToArray());
                    sectionsIndices.Add(indices);
                    processedSections.Add(shadowSections[i]);

                    vertexBufferSize += (uint)vertices.Length;
                    vertices.Dispose();
                }
                else
                {
                    // kill section
                    shadowSections[i].VertexCount = 0;
                    shadowSections[i].PrimitiveCount = 0;
                    shadowSections[i].VertexOffset = 0;
                    shadowSections[i].StartIndex = 0;
                    shadowSections[i].SetPaddedStartIndex(0);
                }
            }

            if (ProfilesLibrary.IsLoaded(ProfileVersion.StarWarsBattlefrontII, ProfileVersion.DeadSpace))
            {
                // update shader block depot mesh parameters
                foreach (var depot in m_shaderBlockDepots)
                {
                    var sbe = depot.GetSectionEntry(lodIndex);
                    for (int i = 0; i < meshLod.Sections.Count; i++)
                    {
                        MeshParamDbBlock meshParams = sbe.GetMeshParams(i);
                        if (meshParams != null)
                        {
                            meshParams.SetParameterValue("!primitiveCount", meshLod.Sections[i].PrimitiveCount);
                            meshParams.SetParameterValue("!vertexStreamOffsets0", meshLod.Sections[i].VertexOffset);
                            meshParams.SetParameterValue("!startIndex", meshLod.Sections[i].StartIndex);
                            meshParams.SetParameterValue("!vertexBufferSize", meshLod.VertexBufferSize);
                            meshParams.SetParameterValue("!indexBufferSize", meshLod.IndexBufferSize);
                            meshParams.IsModified = true;
                        }
                    }

                    App.AssetManager.ModifyRes(depot.ResourceId, depot);
                    m_resEntry.LinkAsset(App.AssetManager.GetResEntry(depot.ResourceId));
                }
            }

            bool largeIndexBuffer = false;
            foreach (var section in meshLod.Sections)
            {
                if (section.VertexCount > 65535)
                {
                    largeIndexBuffer = true;
                    break;
                }
            }

            if (ProfilesLibrary.IsLoaded(ProfileVersion.DragonAgeVeilguard))
            {
                // Veilguard stores the aligned start in both fields and expects the padding to exist in the chunk
                uint paddedStartIndex = 0;
                for (int i = 0; i < processedSections.Count; i++)
                {
                    processedSections[i].StartIndex = paddedStartIndex;
                    processedSections[i].SetPaddedStartIndex(paddedStartIndex);
                    paddedStartIndex += (uint)sectionsIndices[i].Count;

                    if (!largeIndexBuffer && (paddedStartIndex & 1) != 0 && i < processedSections.Count - 1)
                    {
                        sectionsIndices[i].Add(0);
                        paddedStartIndex++;
                    }
                }
            }

            // write out new chunk/inline data
            using (NativeWriter writer = new NativeWriter(new MemoryStream()))
            {
                foreach (byte[] buffer in sectionsVertices)
                {
                    writer.Write(buffer);
                }

                writer.WritePadding(0x10);
                meshLod.VertexBufferSize = (uint)writer.Position;
                foreach (List<uint> buffer in sectionsIndices)
                {
                    foreach (uint index in buffer)
                    {
                        if (largeIndexBuffer)
                        {
                            writer.Write(index);
                        }
                        else
                        {
                            writer.Write((ushort)index);
                        }
                    }
                }
                writer.WritePadding(0x10);
                meshLod.IndexBufferSize = (uint)(writer.Position - meshLod.VertexBufferSize);
                meshLod.SetIndexBufferFormatSize((largeIndexBuffer) ? 4 : 2);

                if (meshLod.ChunkId != Guid.Empty)
                {
                    // modify the chunk
                    App.AssetManager.ModifyChunk(meshLod.ChunkId, writer.ToByteArray());

                    ChunkAssetEntry chunkEntry = App.AssetManager.GetChunkEntry(meshLod.ChunkId);
                    m_resEntry.LinkAsset(chunkEntry);
                }
                else
                {
                    // modify inline data
                    meshLod.SetInlineData(writer.ToByteArray());
                }
            }
        }

        /// <summary>
        /// Matches a node name the exporter gave to a section that has no name of its own, such as depth0 or shadow2
        /// </summary>
        private static string TryParseCategoryName(string nodeName, out int categoryIndex)
        {
            categoryIndex = -1;

            if (string.IsNullOrEmpty(nodeName))
            {
                return null;
            }

            string prefix = nodeName.StartsWith("depth") ? "depth" : (nodeName.StartsWith("shadow") ? "shadow" : null);
            if (prefix == null || nodeName.Length <= prefix.Length)
            {
                return null;
            }

            return int.TryParse(nodeName.Substring(prefix.Length), out categoryIndex) ? prefix : null;
        }

        private void ProcessSection(FbxNode[] sectionNodes, MeshSetLod meshLod, int sectionIndex, MemoryStream verticesBuffer, List<uint> indicesBuffer, uint vertexOffset, ref uint startIndex, bool requireUvs = true)
        {
            MeshSetSection meshSection = meshLod.Sections[sectionIndex];
            uint indexOffset = 0;

            meshSection.VertexOffset = vertexOffset;
            meshSection.StartIndex = startIndex;

            meshSection.VertexCount = 0;
            meshSection.PrimitiveCount = 0;

            List<ushort> boneList = new List<ushort>();
            List<string> boneNames = new List<string>();
            List<string> procBones = new List<string>();

            // load in skeleton
            dynamic skeleton = null;
            if (m_settings != null && m_settings.SkeletonAsset != "")
            {
                skeleton = App.AssetManager.GetEbx(App.AssetManager.GetEbxEntry(m_settings.SkeletonAsset)).RootObject;
            }

            // collect bones first
            bool isComposite = m_meshSet.Type == MeshType.MeshType_Composite;

            if (isComposite)
            {
                // composite sections skin to the parts of the mesh, so the bone list is the part list
                for (int i = 0; i < m_compositeParts.Count; i++)
                {
                    boneList.Add((ushort)i);
                    boneNames.Add("PART_" + i);
                }

                meshSection.SetBones(boneList.ToArray());
                meshLod.AddBones(boneList.ToArray(), boneNames.ToArray());

                boneList.Clear();
                boneList.AddRange(boneNames.Select((n, i) => (ushort)i));
            }

            foreach (FbxNode sectionNode in sectionNodes)
            {
                if (sectionNode == null)
                {
                    continue;
                }

                FbxNodeAttribute attr = sectionNode.GetNodeAttribute(FbxNodeAttribute.EType.eMesh);
                FbxMesh fmesh = new FbxMesh(attr);
                FbxSkin fskin = (fmesh.GetDeformerCount(FbxDeformer.EDeformerType.eSkin) != 0)
                    ? new FbxSkin(fmesh.GetDeformer(0, FbxDeformer.EDeformerType.eSkin))
                    : null;

                if (fskin != null && !isComposite)
                {
                    // composite meshes have no external skeleton, their bone list is the part list
                    // collect any procedural bones
                    foreach (FbxCluster cluster in fskin.Clusters)
                    {
                        FbxNode bone = cluster.GetLink();
                        if (bone.Name.StartsWith("PROC"))
                        {
                            if (!procBones.Contains(bone.Name))
                            {
                                procBones.Add(bone.Name);
                            }
                        }
                    }

                    VertexElementFormat boneIndicesFormat = meshSection.GeometryDeclDesc[0].Elements.FirstOrDefault(elem => elem.Usage == VertexElementUsage.BoneIndices).Format;

                    // MEC/BF1/SWBF2/BFV/Anthem/FIFA19/FIFA20/BFN/SWS
                    //if (ProfilesLibrary.IsLoaded(ProfileVersion.MirrorsEdgeCatalyst, ProfileVersion.Fifa17, ProfileVersion.Fifa18,
                    //    ProfileVersion.Battlefield5, ProfileVersion.StarWarsBattlefrontII, ProfileVersion.Madden19,
                    //    ProfileVersion.Fifa19, ProfileVersion.Anthem, ProfileVersion.Madden20,
                    //    ProfileVersion.Fifa20, ProfileVersion.StarWarsSquadrons))
                    if (boneIndicesFormat == VertexElementFormat.UShort4)
                    {
                        // ushort/uint, can handle long lists so just put all bones into sections
                        for (int i = 0; i < skeleton.BoneNames.Count; i++)
                        {
                            if (!boneList.Contains((ushort)i))
                            {
                                boneList.Add((ushort)i);
                                boneNames.Add(skeleton.BoneNames[i]);
                            }
                        }
                    }
                    else
                    {
                        // byte, can only handle sublists, so only obtain bones used
                        foreach (FbxCluster cluster in fskin.Clusters)
                        {
                            if (cluster.ControlPointIndicesCount == 0)
                            {
                                continue;
                            }

                            FbxNode bone = cluster.GetLink();
                            ushort idx = (ushort)skeleton.BoneNames.IndexOf(bone.Name);

                            if (!boneList.Contains(idx))
                            {
                                boneList.Add(idx);
                                boneNames.Add(skeleton.BoneNames[idx]);
                            }
                        }
                    }

                    foreach (string bone in procBones)
                    {
                        ushort boneIdx = ushort.Parse(bone.Replace("PROC_Bone", ""));
                        for (int i = 0; i <= boneIdx; i++)
                        {
                            if (!boneList.Contains((ushort)(skeleton.BoneNames.Count + i)))
                            {
                                boneList.Add((ushort)(skeleton.BoneNames.Count + i));
                                boneNames.Add("PROC_Bone" + i);
                            }
                        }
                    }
                }
            }

            ushort[] boneListArray = boneList.ToArray();
            string[] boneNamesArray = boneNames.ToArray();

            if (!isComposite)
            {
                Array.Sort(boneListArray, boneNamesArray);

                meshSection.SetBones(boneListArray);
                meshLod.AddBones(boneListArray, boneNamesArray);
            }

            boneList.Clear();
            boneList.AddRange(boneListArray);

            foreach (FbxNode sectionNode in sectionNodes)
            {
                if (sectionNode == null)
                {
                    continue;
                }

                // obtain the mesh component of the node
                FbxNodeAttribute attr = sectionNode.GetNodeAttribute(FbxNodeAttribute.EType.eMesh);
                FbxMesh fmesh = new FbxMesh(attr);
                FbxSkin fskin = (fmesh.GetDeformerCount(FbxDeformer.EDeformerType.eSkin) != 0)
                    ? new FbxSkin(fmesh.GetDeformer(0, FbxDeformer.EDeformerType.eSkin))
                    : null;

                // check for mandatory UVs/tangents/binormals
                if (requireUvs)
                {
                    if (fmesh.GetElementUV(0, FbxLayerElement.EType.eUnknown) == null)
                    {
                        throw new FBXImportMissingUvsException();
                    }

                    if (fmesh.GetElementTangent(0) == null || fmesh.GetElementBinormal(0) == null)
                    {
                        throw new FBXImportMissingTangentsException();
                    }
                }
                else
                {
                    // a depth or shadow section legitimately carries no uvs, so the layers are
                    // optional here and the vertex is written with zero normals
                }

                Matrix sectionMatrix = new FbxMatrix(sectionNode.EvaluateGlobalTransform()).ToSharpDX();

                List<List<ushort>> boneIndices = new List<List<ushort>>();
                List<List<byte>> boneWeights = new List<List<byte>>();
                int totalBoneInfluences = 0;

                // grab all the indices/weights from the skin clusters
                if (fskin != null)
                {
                    // collect all indices and weights
                    foreach (FbxCluster cluster in fskin.Clusters)
                    {
                        if (cluster.ControlPointIndicesCount == 0)
                        {
                            continue;
                        }

                        int[] tmpIndices = cluster.GetControlPointIndices();
                        double[] tmpWeights = cluster.GetControlPointWeights();

                        FbxNode bone = cluster.GetLink();
                        ushort boneIdx = 0xFFFF;

                        if (isComposite)
                        {
                            // composite parts are named PART_n and map straight onto the part index
                            int partIndex;
                            if (!TryParsePartIndex(bone.Name, out partIndex) || partIndex >= boneList.Count)
                            {
                                continue;
                            }

                            boneIdx = (ushort)partIndex;
                        }
                        else if (procBones.Contains(bone.Name))
                        {
                            // append 0x8000 to proc bones
                            boneIdx = (ushort)(0x8000 | ushort.Parse(bone.Name.Replace("PROC_Bone", "")));
                        }
                        else
                        {
                            boneIdx = (ushort)skeleton.BoneNames.IndexOf(bone.Name);
                            boneIdx = (ushort)boneList.IndexOf(boneIdx);
                        }

                        for (int i = 0; i < tmpIndices.Length; i++)
                        {
                            int idx = tmpIndices[i];
                            while (boneIndices.Count <= idx)
                            {
                                boneIndices.Add(new List<ushort>());
                                boneWeights.Add(new List<byte>());
                            }

                            if (((byte)Math.Round(tmpWeights[i] * 255.0)) > 0)
                            {
                                boneIndices[idx].Add(boneIdx);
                                boneWeights[idx].Add((byte)Math.Round(tmpWeights[i] * 255.0));
                            }
                        }
                    }

                    totalBoneInfluences = meshSection.BonesPerVertex;
                }

                // Write vertices into a temp import buffer, checking to see if there is a matching vertex already
                // stored, if so, return existing index,otherwise add new vertex and return the new index, this should reduce the
                // redundant vertices, but also ensure that vertices are duplicated in places where normals or UVs may differ

                List<DbObject> vertices = new List<DbObject>();
                vertices.AddRange(new DbObject[fmesh.ControlPointsCount]);

                List<int>[] indexToVertexMap = new List<int>[fmesh.ControlPointsCount];
                List<int> indices = new List<int>();
                IntPtr buffer = fmesh.GetControlPoints();
                int foundBoneInfluences = 0;

                for (int i = 0; i < fmesh.PolygonCount; i++)
                {
                    //check if polygon is comprised of more than 3 vertices
                    if (fmesh.GetPolygonSize(i) != 3)
                    {
                        throw new FBXImportNotTriangulatedException(sectionNode.Name);
                    }
                    for (int j = 0; j < 3; j++)
                    {
                        //int index = (i * 3) + j;
                        int vertexIndex = fmesh.GetPolygonIndex(i, j);
                        DbObject vertex = DbObject.CreateObject();

                        Vector4 position;
                        Vector3 normal = Vector3.Zero;
                        Vector3 tangent = Vector3.Zero;
                        Vector3 binormal = Vector3.Zero;
                        ushort[] finalBoneIndices = null;
                        byte[] finalBoneWeights = null;

                        // position
                        unsafe
                        {
                            double* pointsPtr = (double*)(buffer + (vertexIndex * 32));
                            position = new Vector4((float)pointsPtr[XAxis] * Scale, (float)pointsPtr[YAxis] * Scale, (float)(pointsPtr[ZAxis] * FlipZ) * Scale, 1.0f);
                        }

                        // normal, tangent and binormal are only mandatory for the renderable
                        // sections, a depth or shadow section may carry none of them
                        {
                            FbxLayerElementNormal layerElemNormal = fmesh.GetElementNormal(0);
                            if (layerElemNormal != null)
                            {
                                int mappingIndex = (layerElemNormal.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                int actualIndex = mappingIndex;
                                if (layerElemNormal.ReferenceMode != EReferenceMode.eDirect)
                                {
                                    layerElemNormal.IndexArray.GetAt(mappingIndex, out actualIndex);
                                }

                                layerElemNormal.DirectArray.GetAt(actualIndex, out Vector4 tmp);
                                normal = new Vector3(tmp[XAxis], tmp[YAxis], tmp[ZAxis] * FlipZ);
                            }
                        }

                        {
                            FbxLayerElementTangent layerElemTangent = fmesh.GetElementTangent(0);
                            if (layerElemTangent != null)
                            {
                                int mappingIndex = (layerElemTangent.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                int actualIndex = mappingIndex;
                                if (layerElemTangent.ReferenceMode != EReferenceMode.eDirect)
                                {
                                    layerElemTangent.IndexArray.GetAt(mappingIndex, out actualIndex);
                                }

                                layerElemTangent.DirectArray.GetAt(actualIndex, out Vector4 tmp);
                                tangent = new Vector3(tmp[XAxis], tmp[YAxis], tmp[ZAxis] * FlipZ);
                            }
                        }

                        {
                            FbxLayerElementBinormal layerElemBinormal = fmesh.GetElementBinormal(0);
                            if (layerElemBinormal != null)
                            {
                                int mappingIndex = (layerElemBinormal.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                int actualIndex = mappingIndex;
                                if (layerElemBinormal.ReferenceMode != EReferenceMode.eDirect)
                                {
                                    layerElemBinormal.IndexArray.GetAt(mappingIndex, out actualIndex);
                                }

                                layerElemBinormal.DirectArray.GetAt(actualIndex, out Vector4 tmp);
                                binormal = new Vector3(tmp[XAxis], tmp[YAxis], tmp[ZAxis] * FlipZ);
                            }
                        }

                        // indices/weights
                        if (fskin != null)
                        {
                            List<ushort> localBoneIndices = new List<ushort>();
                            List<byte> localBoneWeights = new List<byte>();

                            // sort indices/weights by biggest influence
                            var boneIndicesAndWeights = boneIndices[vertexIndex].Select((boneIndex, z) => new { boneIndex, boneWeight = boneWeights[vertexIndex][z] });
                            boneIndicesAndWeights = boneIndicesAndWeights.OrderByDescending(a => a.boneWeight);

                            localBoneIndices.AddRange(boneIndicesAndWeights.Select(a => a.boneIndex));
                            localBoneWeights.AddRange(boneIndicesAndWeights.Select(a => a.boneWeight));

                            foundBoneInfluences = (localBoneIndices.Count > foundBoneInfluences) ? localBoneIndices.Count : foundBoneInfluences;

                            if (localBoneIndices.Count > 0)
                            {
                                while (localBoneIndices.Count > totalBoneInfluences)
                                {
                                    // remove the lowest influence bones
                                    localBoneIndices.RemoveRange(totalBoneInfluences, localBoneIndices.Count - totalBoneInfluences);
                                    localBoneWeights.RemoveRange(totalBoneInfluences, localBoneWeights.Count - totalBoneInfluences);
                                }
                            }
                            else
                            {
                                throw new FBXImportMissingWeightsException();
                            }

                            if (localBoneIndices.Count == 0)
                                throw new FBXImportMissingWeightException(sectionNode.Name);



                            int totalWeight = 0;
                            for (int k = 0; k < localBoneWeights.Count; k++)
                            {
                                totalWeight += localBoneWeights[k];
                            }

                            if (totalWeight != 255)
                            {
                                // normalize remaining weights across the range
                                for (int k = 0; k < localBoneWeights.Count; k++)
                                {
                                    localBoneWeights[k] = (byte)(Math.Round((localBoneWeights[k] / (double)totalWeight) * 255));
                                    if (localBoneWeights[k] <= 0)
                                    {
                                        localBoneIndices[k] = 0;
                                    }
                                }

                                totalWeight = 0;
                                int maxWeight = 0;
                                int maxIndex = -1;

                                for (int k = 0; k < localBoneWeights.Count; k++)
                                {
                                    totalWeight += localBoneWeights[k];
                                    if (localBoneWeights[k] > maxWeight)
                                    {
                                        maxWeight = localBoneWeights[k];
                                        maxIndex = k;
                                    }
                                }
                                if (totalWeight > 0 && totalWeight != 255)
                                {
                                    localBoneWeights[maxIndex] = (byte)(maxWeight + (255 - totalWeight));
                                }

                                else if (totalWeight == 0 && fmesh.ElementVertexColorCount <= 1)
                                {
                                    //System.ArgumentOutOfRangeException | If Vertex Group per Vertex > 8 (LOD 1 - 5)
                                    throw new FBXImportLodsVertexGroupException();
                                }
                                else if (totalWeight == 0 && fmesh.ElementVertexColorCount > 1)
                                {
                                    //System.ArgumentOutOfRangeException | Weights for any given vertex can not be below 0.002
                                    throw new FBXImportWeightsThresholdException();
                                }
                            }

                            // sort by bone indices
                            finalBoneIndices = localBoneIndices.ToArray();
                            finalBoneWeights = localBoneWeights.ToArray();
                            Array.Sort(finalBoneIndices, finalBoneWeights);

                            localBoneIndices.Clear();
                            localBoneWeights.Clear();

                            // resize arrays to hold exactly 8
                            int origCount = finalBoneIndices.Length;
                            for (int z = 0; z < 8 - origCount; z++)
                            {
                                localBoneIndices.Add(finalBoneIndices[0]);
                            }

                            localBoneIndices.AddRange(finalBoneIndices);

                            if (origCount <= 8)
                            {
                                localBoneWeights.AddRange(new byte[8 - origCount]);
                            }
                            else
                            {
                                //System.OverflowException | If Vertex Group per Vertex > 8 (LOD 0)
                                throw new FBXImportVertexGroupException();
                            }

                            localBoneWeights.AddRange(finalBoneWeights);

                            // finalize
                            finalBoneIndices = localBoneIndices.ToArray();
                            finalBoneWeights = localBoneWeights.ToArray();
                        }

                        vertex.SetValue("Pos", position);
                        vertex.SetValue("Binormal", binormal);
                        vertex.SetValue("Normal", normal);
                        vertex.SetValue("Tangent", tangent);

                        // add mandatory UV channel
                        {
                            FbxLayerElementUV layerUV = fmesh.GetElementUV(0, FbxLayerElement.EType.eUnknown);
                            if (layerUV != null)
                            {
                                int mappingIndex = (layerUV.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                int actualIndex = mappingIndex;
                                if (layerUV.ReferenceMode != EReferenceMode.eDirect)
                                {
                                    layerUV.IndexArray.GetAt(mappingIndex, out actualIndex);
                                }

                                layerUV.DirectArray.GetAt(actualIndex, out Vector2 uv);
                                vertex.SetValue("TexCoord" + 0, uv);
                            }
                        }

                        foreach (GeometryDeclarationDesc.Element elem in meshSection.GeometryDeclDesc[0].Elements)
                        {
                            switch (elem.Usage)
                            {
                                case VertexElementUsage.BoneIndices: vertex.SetValue("BoneIndices", finalBoneIndices); break;
                                case VertexElementUsage.BoneWeights: vertex.SetValue("BoneWeights", finalBoneWeights); break;

                                case VertexElementUsage.Color0:
                                    {
                                        FbxLayerElementVertexColor vc = fmesh.GetElementVertexColor(0);
                                        if (vc != null)
                                        {
                                            int mappingIndex = (vc.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                            int actualIndex = mappingIndex;
                                            if (vc.ReferenceMode != EReferenceMode.eDirect)
                                            {
                                                vc.IndexArray.GetAt(mappingIndex, out actualIndex);
                                            }

                                            vc.DirectArray.GetAt(actualIndex, out ColorBGRA color);
                                            vertex.SetValue("Color0", color);
                                        }
                                    }
                                    break;

                                case VertexElementUsage.Color1:
                                    {
                                        FbxLayerElementVertexColor vc = fmesh.GetElementVertexColor(1);
                                        if (vc != null)
                                        {
                                            int mappingIndex = (vc.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                            int actualIndex = mappingIndex;
                                            if (vc.ReferenceMode != EReferenceMode.eDirect)
                                            {
                                                vc.IndexArray.GetAt(mappingIndex, out actualIndex);
                                            }

                                            vc.DirectArray.GetAt(actualIndex, out ColorBGRA color);
                                            vertex.SetValue("Color1", color);
                                        }
                                    }
                                    break;

                                case VertexElementUsage.MaskUv:
                                    {
                                        FbxLayerElementUV layerUV = fmesh.GetElementUV("MaskUv");
                                        if (layerUV != null)
                                        {
                                            int mappingIndex = (layerUV.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                            int actualIndex = mappingIndex;
                                            if (layerUV.ReferenceMode != EReferenceMode.eDirect)
                                            {
                                                layerUV.IndexArray.GetAt(mappingIndex, out actualIndex);
                                            }

                                            layerUV.DirectArray.GetAt(actualIndex, out Vector2 uv);
                                            vertex.SetValue("MaskUv", uv);
                                        }
                                    }
                                    break;

                                case VertexElementUsage.Delta:
                                    {
                                        FbxLayerElementVertexColor layerColor = fmesh.GetElementVertexColor("Delta");
                                        if (layerColor != null)
                                        {
                                            int mappingIndex = (layerColor.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                            int actualIndex = mappingIndex;
                                            if (layerColor.ReferenceMode != EReferenceMode.eDirect)
                                            {
                                                layerColor.IndexArray.GetAt(mappingIndex, out actualIndex);
                                            }

                                            layerColor.DirectArray.GetAt(actualIndex, out ColorBGRA color);
                                            vertex.SetValue("Delta", color);
                                        }
                                    }
                                    break;

                                case VertexElementUsage.BlendWeights:
                                    {
                                        FbxLayerElementVertexColor layerColor = fmesh.GetElementVertexColor("BlendWeights");
                                        if (layerColor != null)
                                        {
                                            int mappingIndex = (layerColor.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                            int actualIndex = mappingIndex;
                                            if (layerColor.ReferenceMode != EReferenceMode.eDirect)
                                            {
                                                layerColor.IndexArray.GetAt(mappingIndex, out actualIndex);
                                            }

                                            layerColor.DirectArray.GetAt(actualIndex, out ColorBGRA color);
                                            vertex.SetValue("BlendWeights", color.R / 255.0f);
                                        }
                                    }
                                    break;

                                case VertexElementUsage.RegionIds:
                                    {
                                        FbxLayerElementVertexColor layerColor = fmesh.GetElementVertexColor("RegionIds");
                                        if (layerColor != null)
                                        {
                                            int mappingIndex = (layerColor.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                            int actualIndex = mappingIndex;
                                            if (layerColor.ReferenceMode != EReferenceMode.eDirect)
                                            {
                                                layerColor.IndexArray.GetAt(mappingIndex, out actualIndex);
                                            }

                                            layerColor.DirectArray.GetAt(actualIndex, out ColorBGRA color);
                                            vertex.SetValue("RegionIds", (int)color.R);
                                        }
                                    }
                                    break;

                                case VertexElementUsage.SubMaterialIndex:
                                    {
                                        FbxLayerElementVertexColor layerColor = fmesh.GetElementVertexColor("SubMaterialIndex");
                                        if (layerColor != null)
                                        {
                                            int mappingIndex = (layerColor.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                            int actualIndex = mappingIndex;
                                            if (layerColor.ReferenceMode != EReferenceMode.eDirect)
                                            {
                                                layerColor.IndexArray.GetAt(mappingIndex, out actualIndex);
                                            }

                                            layerColor.DirectArray.GetAt(actualIndex, out ColorBGRA color);
                                            vertex.SetValue("SubMaterialIndex", color);
                                        }
                                    }
                                    break;

                                case VertexElementUsage.Pos:
                                case VertexElementUsage.BinormalSign:
                                case VertexElementUsage.Binormal:
                                case VertexElementUsage.Normal:
                                case VertexElementUsage.Tangent:
                                case VertexElementUsage.TangentSpace:
                                case VertexElementUsage.TexCoord0:
                                case VertexElementUsage.RadiosityTexCoord:
                                    {
                                        FbxLayerElementUV layerUV = fmesh.GetElementUV("RadiosityTexCoord");
                                        if (layerUV != null)
                                        {
                                            int mappingIndex = (layerUV.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                            int actualIndex = mappingIndex;
                                            if (layerUV.ReferenceMode != EReferenceMode.eDirect)
                                                layerUV.IndexArray.GetAt(mappingIndex, out actualIndex);

                                            layerUV.DirectArray.GetAt(actualIndex, out Vector2 uv);
                                            vertex.SetValue("RadiosityTexCoord", uv);
                                        }
                                    }
                                    break;
                                case VertexElementUsage.DisplacementMapTexCoord:
                                case VertexElementUsage.BoneIndices2:
                                case VertexElementUsage.BoneWeights2:
                                case VertexElementUsage.Unknown:
                                    break;

                                default:
                                    {
                                        if (elem.Usage >= VertexElementUsage.TexCoord1 && elem.Usage <= VertexElementUsage.TexCoord7)
                                        {
                                            int uvIndex = (int)(elem.Usage - VertexElementUsage.TexCoord0);
                                            FbxLayerElementUV layerUV = fmesh.GetElementUV(uvIndex, FbxLayerElement.EType.eUnknown);
                                            if (layerUV != null)
                                            {
                                                int mappingIndex = (layerUV.MappingMode == EMappingMode.eByControlPoint) ? vertexIndex : (i * 3) + j;
                                                int actualIndex = mappingIndex;
                                                if (layerUV.ReferenceMode != EReferenceMode.eDirect)
                                                {
                                                    layerUV.IndexArray.GetAt(mappingIndex, out actualIndex);
                                                }

                                                layerUV.DirectArray.GetAt(actualIndex, out Vector2 uv);
                                                vertex.SetValue("TexCoord" + uvIndex, uv);
                                            }
                                        }
                                        else
                                        {
                                            throw new FBXImportUnimplementDataTypeException(elem.Usage);
                                        }
                                    }
                                    break;
                            }
                        }

                        int foundIdx = -1;
                        if (indexToVertexMap[vertexIndex] != null)
                        {
                            foreach (int idx in indexToVertexMap[vertexIndex])
                            {
                                if (vertices[idx].GetValue<Vector4>("Pos") != vertex.GetValue<Vector4>("Pos"))
                                {
                                    continue;
                                }

                                if (vertices[idx].GetValue<Vector3>("Normal") != vertex.GetValue<Vector3>("Normal"))
                                {
                                    continue;
                                }

                                if (vertices[idx].GetValue<Vector3>("Tangent") != vertex.GetValue<Vector3>("Tangent"))
                                {
                                    continue;
                                }

                                if (vertices[idx].GetValue<Vector3>("Binormal") != vertex.GetValue<Vector3>("Binormal"))
                                {
                                    continue;
                                }

                                for (int k = 0; k < 8; k++)
                                {
                                    string channelName = "TexCoord" + k;
                                    if (vertex.HasValue(channelName))
                                    {
                                        if (vertices[idx].GetValue<Vector2>(channelName) != vertex.GetValue<Vector2>(channelName))
                                        {
                                            foundIdx = -2;
                                            break;
                                        }

                                    }
                                }

                                if (foundIdx == -1)
                                {
                                    foundIdx = idx;
                                    break;
                                }
                            }
                        }
                        else
                        {
                            indexToVertexMap[vertexIndex] = new List<int>();
                        }

                        if (foundIdx < 0)
                        {
                            if (vertices[vertexIndex] == null)
                            {
                                vertices[vertexIndex] = vertex;
                                indexToVertexMap[vertexIndex].Add(vertexIndex);
                                indices.Add(vertexIndex);
                            }
                            else
                            {
                                vertices.Add(vertex);
                                indexToVertexMap[vertexIndex].Add(vertices.Count - 1);
                                indices.Add(vertices.Count - 1);
                            }
                        }
                        else
                        {
                            indices.Add(foundIdx);
                        }
                    }
                }

                //if (foundBoneInfluences > totalBoneInfluences)
                //{
                //    // display warning about mismatching bones per vertex
                //    logger.LogWarning("Imported section '" + sectionNode.Name + "' contains " + foundBoneInfluences + " bones per vertex when the maximum for this section is " + totalBoneInfluences + " bones per vertex. Extra bone influences have been removed. This may result in incorrect skinning");
                //}

                // find and remove any redundant vertices
                List<int> indexToIndexMap = new List<int>(new int[vertices.Count]);
                int actualVertexId = 0;

                for (int vertexId = 0; vertexId < vertices.Count; vertexId++, actualVertexId++)
                {
                    if (vertices[vertexId] == null)
                    {
                        vertices.RemoveAt(vertexId);
                        vertexId--;
                    }
                    else
                    {
                        indexToIndexMap[actualVertexId] = vertexId;
                    }
                }

                // write new vertices
                using (NativeWriter chunkWriter = new NativeWriter(verticesBuffer, true))
                {
                    chunkWriter.Position = chunkWriter.Length;

                    for (int i = 0; i < meshSection.GeometryDeclDesc[0].Streams.Length; i++)
                    {
                        GeometryDeclarationDesc.Stream stream = meshSection.GeometryDeclDesc[0].Streams[i];
                        if (stream.VertexStride == 0)
                        {
                            continue;
                        }

                        foreach (DbObject vertex in vertices)
                        {
                            Vector4 tmp = vertex.GetValue<Vector4>("Pos");
                            Vector4 position = Vector3.Transform(new Vector3(tmp.X, tmp.Y, tmp.Z), sectionMatrix);

                            Vector3 normal = Vector3.TransformNormal(vertex.GetValue<Vector3>("Normal"), sectionMatrix);
                            Vector3 tangent = Vector3.TransformNormal(vertex.GetValue<Vector3>("Tangent"), sectionMatrix);
                            Vector3 binormal = Vector3.TransformNormal(vertex.GetValue<Vector3>("Binormal"), sectionMatrix);

                            // for some reason the tangent gets stored inverted
                            tangent *= -1.0f;

                            ushort[] finalBoneIndices = vertex.GetValue<ushort[]>("BoneIndices");
                            byte[] finalBoneWeights = vertex.GetValue<byte[]>("BoneWeights");
                            
                            // for some reason some rigid meshes have bone indices and weights
                            // so we just make them all 0
                            if (finalBoneIndices == null)
                            {
                                finalBoneIndices = new ushort[8];
                            }
                            if (finalBoneWeights == null)
                            {
                                finalBoneWeights = new byte[8];
                            }

                            int currentStride = 0;
                            foreach (GeometryDeclarationDesc.Element elem in meshSection.GeometryDeclDesc[0].Elements)
                            {
                                if (elem.Usage == VertexElementUsage.Unknown)
                                {
                                    continue;
                                }

                                if (elem.StreamIndex == i && currentStride < stream.VertexStride)
                                {
                                    switch (elem.Usage)
                                    {
                                        case VertexElementUsage.Pos:
                                            {
                                                if (elem.Format == VertexElementFormat.Float3 || elem.Format == VertexElementFormat.Float4)
                                                {
                                                    chunkWriter.Write(position.X);
                                                    chunkWriter.Write(position.Y);
                                                    chunkWriter.Write(position.Z);

                                                    if (elem.Format == VertexElementFormat.Float4)
                                                    {
                                                        chunkWriter.Write(1.0f);
                                                    }
                                                }
                                                else if (elem.Format == VertexElementFormat.Half3 || elem.Format == VertexElementFormat.Half4)
                                                {
                                                    chunkWriter.Write(HalfUtils.Pack(position.X));
                                                    chunkWriter.Write(HalfUtils.Pack(position.Y));
                                                    chunkWriter.Write(HalfUtils.Pack(position.Z));

                                                    if (elem.Format == VertexElementFormat.Half4)
                                                    {
                                                        chunkWriter.Write(HalfUtils.Pack(1.0f));
                                                    }
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.BinormalSign:
                                            {
                                                if (elem.Format == VertexElementFormat.Half)
                                                {
                                                    chunkWriter.Write(HalfUtils.Pack((Vector3.Dot(binormal, Vector3.Cross(normal, tangent))) < 0.0f ? 1.0f : -1.0f));
                                                }
                                                else if (elem.Format == VertexElementFormat.Half4 || elem.Format == VertexElementFormat.Float4)
                                                {
                                                    if (elem.Format == VertexElementFormat.Half4)
                                                    {
                                                        chunkWriter.Write(HalfUtils.Pack(tangent.X));
                                                        chunkWriter.Write(HalfUtils.Pack(tangent.Y));
                                                        chunkWriter.Write(HalfUtils.Pack(tangent.Z));
                                                        chunkWriter.Write(HalfUtils.Pack((Vector3.Dot(binormal, Vector3.Cross(normal, tangent))) < 0.0f ? 1.0f : -1.0f));
                                                    }
                                                    else
                                                    {
                                                        chunkWriter.Write(tangent.X);
                                                        chunkWriter.Write(tangent.Y);
                                                        chunkWriter.Write(tangent.Z);
                                                        chunkWriter.Write((Vector3.Dot(binormal, Vector3.Cross(normal, tangent))) < 0.0f ? 1.0f : -1.0f);
                                                    }
                                                }
                                                else
                                                {
                                                    chunkWriter.Write((Vector3.Dot(binormal, Vector3.Cross(normal, tangent))) < 0.0f ? 1.0f : -1.0f);
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.BoneIndices:
                                            {
                                                if (elem.Format == VertexElementFormat.UShort4)
                                                {
                                                    chunkWriter.Write(finalBoneIndices[4]);
                                                    chunkWriter.Write(finalBoneIndices[5]);
                                                    chunkWriter.Write(finalBoneIndices[6]);
                                                    chunkWriter.Write(finalBoneIndices[7]);
                                                }
                                                else
                                                {
                                                    chunkWriter.Write((byte)finalBoneIndices[4]);
                                                    chunkWriter.Write((byte)finalBoneIndices[5]);
                                                    chunkWriter.Write((byte)finalBoneIndices[6]);
                                                    chunkWriter.Write((byte)finalBoneIndices[7]);
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.BoneWeights:
                                            {
                                                chunkWriter.Write(finalBoneWeights[4]);
                                                chunkWriter.Write(finalBoneWeights[5]);
                                                chunkWriter.Write(finalBoneWeights[6]);
                                                chunkWriter.Write(finalBoneWeights[7]);
                                            }
                                            break;

                                        case VertexElementUsage.BoneIndices2:
                                            {
                                                if (elem.Format == VertexElementFormat.UShort4)
                                                {
                                                    chunkWriter.Write(finalBoneIndices[0]);
                                                    chunkWriter.Write(finalBoneIndices[1]);
                                                    chunkWriter.Write(finalBoneIndices[2]);
                                                    chunkWriter.Write(finalBoneIndices[3]);
                                                }
                                                else
                                                {
                                                    chunkWriter.Write((byte)finalBoneIndices[0]);
                                                    chunkWriter.Write((byte)finalBoneIndices[1]);
                                                    chunkWriter.Write((byte)finalBoneIndices[2]);
                                                    chunkWriter.Write((byte)finalBoneIndices[3]);
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.BoneWeights2:
                                            {
                                                chunkWriter.Write(finalBoneWeights[0]);
                                                chunkWriter.Write(finalBoneWeights[1]);
                                                chunkWriter.Write(finalBoneWeights[2]);
                                                chunkWriter.Write(finalBoneWeights[3]);
                                            }
                                            break;

                                        case VertexElementUsage.Binormal:
                                            {
                                                chunkWriter.Write(HalfUtils.Pack(binormal.X));
                                                chunkWriter.Write(HalfUtils.Pack(binormal.Y));
                                                chunkWriter.Write(HalfUtils.Pack(binormal.Z));
                                                chunkWriter.Write(HalfUtils.Pack(1.0f));
                                            }
                                            break;

                                        case VertexElementUsage.Normal:
                                            {
                                                chunkWriter.Write(HalfUtils.Pack(normal.X));
                                                chunkWriter.Write(HalfUtils.Pack(normal.Y));
                                                chunkWriter.Write(HalfUtils.Pack(normal.Z));
                                                chunkWriter.Write(HalfUtils.Pack(1.0f));
                                            }
                                            break;

                                        case VertexElementUsage.Tangent:
                                            {
                                                chunkWriter.Write(HalfUtils.Pack(tangent.X));
                                                chunkWriter.Write(HalfUtils.Pack(tangent.Y));
                                                chunkWriter.Write(HalfUtils.Pack(tangent.Z));
                                                chunkWriter.Write(HalfUtils.Pack(1.0f));
                                            }
                                            break;

                                        case VertexElementUsage.TangentSpace:
                                            {
                                                if (elem.Format == VertexElementFormat.UInt)
                                                {
                                                    // tangent space packed as a quaternion in a uint
                                                    uint ts = TangentSpaceCompression.PackQuaternion(tangent, binormal, normal);

                                                    chunkWriter.Write(ts);
                                                }
                                                else
                                                {
                                                    // axis angle normals (packed as either UByte4N or UShort4N)
                                                    Vector4 axisAngle = TangentSpaceCompression.PackAxisAngle(tangent, binormal, normal);

                                                    // convert to vertex element format
                                                    if (elem.Format == VertexElementFormat.UByte4N)
                                                    {
                                                        axisAngle[0] = MathUtil.Clamp(axisAngle[0], 0f, 1f);
                                                        axisAngle[1] = MathUtil.Clamp(axisAngle[1], 0f, 1f);
                                                        axisAngle[2] = MathUtil.Clamp(axisAngle[2], 0f, 1f);
                                                        axisAngle[3] = MathUtil.Clamp(axisAngle[3], 0f, 1f);

                                                        int iX = (int)(axisAngle.X * 255f + 0.5f);
                                                        int iY = (int)(axisAngle.Y * 255f + 0.5f);
                                                        int iZ = (int)(axisAngle.Z * 255f + 0.5f);
                                                        int iW = (int)(axisAngle.W * 255f + 0.5f);
                                                        chunkWriter.Write((iX & 0xFF) | ((iY & 0xFF) << 8) | ((iZ & 0xFF) << 16) | ((iW & 0xFF) << 24));
                                                    }
                                                    else if (elem.Format == VertexElementFormat.UShort4N)
                                                    {
                                                        chunkWriter.Write((ushort)Math.Round(MathUtil.Clamp(axisAngle.X * 65535f, 0f, 65535f)));
                                                        chunkWriter.Write((ushort)Math.Round(MathUtil.Clamp(axisAngle.Y * 65535f, 0f, 65535f)));
                                                        chunkWriter.Write((ushort)Math.Round(MathUtil.Clamp(axisAngle.Z * 65535f, 0f, 65535f)));
                                                        chunkWriter.Write((ushort)Math.Round(MathUtil.Clamp(axisAngle.W * 65535f, 0f, 65535f)));
                                                    }
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.RadiosityTexCoord:
                                            {
                                                if (vertex.HasValue("RadiosityTexCoord"))
                                                {
                                                    Vector2 uv = vertex.GetValue<Vector2>("RadiosityTexCoord");
                                                    chunkWriter.Write(HalfUtils.Pack(uv.X));
                                                    chunkWriter.Write(HalfUtils.Pack(1.0f - uv.Y));
                                                }
                                                else
                                                {
                                                    chunkWriter.Write((ushort)0);
                                                    chunkWriter.Write((ushort)0);
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.Color0:
                                            {
                                                if (vertex.HasValue("Color0"))
                                                {
                                                    ColorBGRA color = vertex.GetValue<ColorBGRA>("Color0");
                                                    chunkWriter.Write(color.R);
                                                    chunkWriter.Write(color.G);
                                                    chunkWriter.Write(color.B);
                                                    chunkWriter.Write(color.A);
                                                }
                                                else
                                                {
                                                    chunkWriter.Write(0);
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.Color1:
                                            {
                                                if (vertex.HasValue("Color1"))
                                                {
                                                    ColorBGRA color = vertex.GetValue<ColorBGRA>("Color0");
                                                    chunkWriter.Write(color.R);
                                                    chunkWriter.Write(color.G);
                                                    chunkWriter.Write(color.B);
                                                    chunkWriter.Write(color.A);
                                                }
                                                else
                                                {
                                                    chunkWriter.Write(0);
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.MaskUv:
                                            {
                                                if (vertex.HasValue("MaskUv"))
                                                {
                                                    Vector2 uv = vertex.GetValue<Vector2>("MaskUv");
                                                    chunkWriter.Write((short)((uv.X * 2 - 1) * short.MaxValue));
                                                    chunkWriter.Write((short)((uv.Y * 2 - 1) * short.MaxValue));
                                                }
                                                else
                                                {
                                                    chunkWriter.Write((ushort)0);
                                                    chunkWriter.Write((ushort)0);
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.Delta:
                                            {
                                                if (vertex.HasValue("Delta"))
                                                {
                                                    ColorBGRA color = vertex.GetValue<ColorBGRA>("Delta");
                                                    chunkWriter.Write(HalfUtils.Pack(color.R * 255.0f));
                                                    chunkWriter.Write(HalfUtils.Pack(color.G * 255.0f));
                                                    chunkWriter.Write(HalfUtils.Pack(color.B * 255.0f));
                                                    chunkWriter.Write(HalfUtils.Pack(color.A * 255.0f));
                                                }
                                                else
                                                {
                                                    chunkWriter.Write(HalfUtils.Pack(0));
                                                    chunkWriter.Write(HalfUtils.Pack(0));
                                                    chunkWriter.Write(HalfUtils.Pack(0));
                                                    chunkWriter.Write(HalfUtils.Pack(0));
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.BlendWeights:
                                            {
                                                if (vertex.HasValue("BlendWeights"))
                                                {
                                                    float x = vertex.GetValue<float>("BlendWeights");
                                                    chunkWriter.Write(x);
                                                }
                                                else
                                                {
                                                    chunkWriter.Write(0.0f);
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.RegionIds:
                                            {
                                                if (vertex.HasValue("RegionIds"))
                                                {
                                                    int x = vertex.GetValue<int>("RegionIds");
                                                    chunkWriter.Write(x);
                                                }
                                                else
                                                {
                                                    chunkWriter.Write(0);
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.SubMaterialIndex:
                                            {
                                                if (vertex.HasValue("SubMaterialIndex"))
                                                {
                                                    ColorBGRA subMaterialIndex = vertex.GetValue<ColorBGRA>("SubMaterialIndex");
                                                    chunkWriter.Write(subMaterialIndex.R);
                                                    chunkWriter.Write(subMaterialIndex.G);
                                                    chunkWriter.Write(subMaterialIndex.B);
                                                    chunkWriter.Write(subMaterialIndex.A);
                                                }
                                                else
                                                {
                                                    chunkWriter.Write(0);
                                                }
                                            }
                                            break;

                                        case VertexElementUsage.Unknown:
                                            break;

                                        default:
                                            {
                                                if (elem.Usage >= VertexElementUsage.TexCoord0 && elem.Usage <= VertexElementUsage.TexCoord7)
                                                {
                                                    string channelName = "TexCoord" + (int)(elem.Usage - VertexElementUsage.TexCoord0);
                                                    if (vertex.HasValue(channelName))
                                                    {
                                                        Vector2 uv = vertex.GetValue<Vector2>(channelName);
                                                        if (elem.Format == VertexElementFormat.Float2)
                                                        {
                                                            chunkWriter.Write(uv.X);
                                                            chunkWriter.Write(1.0f - uv.Y);
                                                        }
                                                        else
                                                        {
                                                            chunkWriter.Write(HalfUtils.Pack(uv.X));
                                                            chunkWriter.Write(HalfUtils.Pack(1.0f - uv.Y));
                                                        }
                                                    }
                                                    else
                                                    {
                                                        if (elem.Format == VertexElementFormat.Float2)
                                                        {
                                                            chunkWriter.Write((float)0);
                                                            chunkWriter.Write((float)0);
                                                        }
                                                        else
                                                        {
                                                            chunkWriter.Write((ushort)0);
                                                            chunkWriter.Write((ushort)0);
                                                        }
                                                    }
                                                }
                                                else
                                                {
                                                    throw new FBXImportUnimplementDataTypeException(elem.Usage);
                                                }
                                            }
                                            break;
                                    }

                                    currentStride += elem.Size;
                                }
                            }

                            // rivals pads the vertex stride
                            if (currentStride != stream.VertexStride)
                            {
                                chunkWriter.Position += stream.VertexStride - currentStride;
                            }
                        }
                    }

                    meshSection.VertexCount += (uint)vertices.Count;
                }

                // write indices
                int numIndices = 0;
                for (int i = 0; i < indices.Count; i++)
                {
                    indicesBuffer.Add((uint)(indexOffset + indexToIndexMap[indices[i]]));
                    numIndices++;
                }

                meshSection.PrimitiveCount += (uint)(numIndices / 3);

                startIndex += (uint)numIndices;
                indexOffset += (uint)vertices.Count;
            }
        }
    }
}
