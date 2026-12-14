using System;
using System.Collections.Generic;
using UnityEngine;

namespace GameLifter.SDK
{
    /// <summary>
    /// Serializable 3D position vector matching Protocol 1.0 <c>UnityVector3</c>.
    /// </summary>
    [Serializable]
    public class HierarchyVector3
    {
        public float x;
        public float y;
        public float z;
    }

    /// <summary>
    /// Serializable GameObject node matching Protocol 1.0 <c>UnityHierarchyNode</c>.
    /// </summary>
    [Serializable]
    public class HierarchyNode
    {
        public int instanceId;
        public int parentId;
        public string name;
        public string scene;
        public bool active;
        public int childCount;
        public string[] components;
        public HierarchyVector3 position;
    }

    /// <summary>
    /// Paginated hierarchy response matching Protocol 1.0 <c>UnityHierarchyPage</c>.
    /// </summary>
    [Serializable]
    public class HierarchyPage
    {
        public HierarchyNode[] nodes;
        public int nextOffset;
        public bool hasMore;
    }

    /// <summary>
    /// Serializable data transfer object representing basic discovered information
    /// about a Unity GameObject. Never serializes raw UnityEngine.GameObject instances.
    /// </summary>
    [Serializable]
    public class GameObjectInfo
    {
        public string name;
        public int instanceId;
        public bool activeInHierarchy;
        public bool activeSelf;
        public string parentName;
        public string path;
    }

    /// <summary>
    /// Provider interface that separates GameObject discovery mechanics from
    /// WebSocket communication and JSON command routing.
    /// </summary>
    public interface IGameObjectDiscoveryProvider
    {
        /// <summary>
        /// Searches for all GameObjects in the loaded game matching the specified name.
        /// </summary>
        GameObjectInfo[] FindByName(string name);

        /// <summary>
        /// Retrieves paginated root GameObjects (<paramref name="parentId"/> == 0)
        /// or direct children of a specific GameObject (<paramref name="parentId"/> != 0).
        /// </summary>
        HierarchyPage GetChildren(int parentId, int offset);
    }

    /// <summary>
    /// Unity runtime implementation of <see cref="IGameObjectDiscoveryProvider"/>.
    /// Executes on the Unity main thread and inspects live Transform/GameObject hierarchies.
    /// </summary>
    public class UnityGameObjectDiscoveryProvider : IGameObjectDiscoveryProvider
    {
        public const int DefaultPageSize = 50;

        private readonly int _pageSize;

        public UnityGameObjectDiscoveryProvider(int pageSize = DefaultPageSize)
        {
            if (pageSize <= 0)
            {
                throw new ArgumentOutOfRangeException("pageSize", "pageSize must be positive.");
            }
            _pageSize = pageSize;
        }

        public HierarchyPage GetChildren(int parentId, int offset)
        {
            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException("offset", "offset must be non-negative.");
            }

            List<Transform> targets = CollectChildTransforms(parentId);
            int totalCount = targets.Count;

            if (offset >= totalCount)
            {
                return new HierarchyPage
                {
                    nodes = new HierarchyNode[0],
                    nextOffset = offset,
                    hasMore = false
                };
            }

            int count = Math.Min(_pageSize, totalCount - offset);
            var nodes = new HierarchyNode[count];
            for (int i = 0; i < count; i++)
            {
                nodes[i] = BuildHierarchyNode(targets[offset + i]);
            }

            int nextOffset = offset + count;
            return new HierarchyPage
            {
                nodes = nodes,
                nextOffset = nextOffset,
                hasMore = nextOffset < totalCount
            };
        }

        private static List<Transform> CollectChildTransforms(int parentId)
        {
            var results = new List<Transform>();
            Transform[] allTransforms = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            if (allTransforms == null)
            {
                if (parentId != 0)
                {
                    throw new KeyNotFoundException("GameObject with instanceId " + parentId + " was not found.");
                }
                return results;
            }

            if (parentId == 0)
            {
                for (int i = 0; i < allTransforms.Length; i++)
                {
                    Transform t = allTransforms[i];
                    if (t != null && t.gameObject != null && t.parent == null)
                    {
                        results.Add(t);
                    }
                }

                // Deterministic order across loaded scenes and DontDestroyOnLoad for stable offset pagination.
                results.Sort(CompareRootTransforms);
                return results;
            }

            Transform parentTransform = null;
            for (int i = 0; i < allTransforms.Length; i++)
            {
                Transform t = allTransforms[i];
                if (t != null && t.gameObject != null && t.gameObject.GetInstanceID() == parentId)
                {
                    parentTransform = t;
                    break;
                }
            }

            if (parentTransform == null)
            {
                throw new KeyNotFoundException("GameObject with instanceId " + parentId + " was not found.");
            }

            int childCount = parentTransform.childCount;
            for (int i = 0; i < childCount; i++)
            {
                Transform child = parentTransform.GetChild(i);
                if (child != null && child.gameObject != null)
                {
                    results.Add(child);
                }
            }

            return results;
        }

        private static int CompareRootTransforms(Transform a, Transform b)
        {
            int sceneCmp = a.gameObject.scene.GetHashCode().CompareTo(b.gameObject.scene.GetHashCode());
            if (sceneCmp != 0)
            {
                return sceneCmp;
            }

            int siblingCmp = a.GetSiblingIndex().CompareTo(b.GetSiblingIndex());
            if (siblingCmp != 0)
            {
                return siblingCmp;
            }

            return a.gameObject.GetInstanceID().CompareTo(b.gameObject.GetInstanceID());
        }

        private static HierarchyNode BuildHierarchyNode(Transform transform)
        {
            GameObject go = transform.gameObject;
            Transform parent = transform.parent;

            Component[] rawComponents = go.GetComponents<Component>();
            var componentNames = new List<string>();
            if (rawComponents != null)
            {
                for (int i = 0; i < rawComponents.Length; i++)
                {
                    Component comp = rawComponents[i];
                    if (comp != null)
                    {
                        Type type = comp.GetType();
                        componentNames.Add(type.FullName ?? type.Name);
                    }
                }
            }

            Vector3 pos = transform.position;
            return new HierarchyNode
            {
                instanceId = go.GetInstanceID(),
                parentId = (parent != null && parent.gameObject != null) ? parent.gameObject.GetInstanceID() : 0,
                name = go.name ?? string.Empty,
                scene = go.scene.IsValid() ? (go.scene.name ?? string.Empty) : string.Empty,
                active = go.activeInHierarchy,
                childCount = transform.childCount,
                components = componentNames.ToArray(),
                position = new HierarchyVector3
                {
                    x = SanitizeFloat(pos.x),
                    y = SanitizeFloat(pos.y),
                    z = SanitizeFloat(pos.z)
                }
            };
        }

        private static float SanitizeFloat(float value)
        {
            return (float.IsNaN(value) || float.IsInfinity(value)) ? 0f : value;
        }
        public GameObjectInfo[] FindByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return new GameObjectInfo[0];
            }

            string targetName = name.Trim();
            List<GameObjectInfo> results = new List<GameObjectInfo>();

            // FindObjectsOfType<Transform>(true) discovers both active and inactive GameObjects in loaded scenes (Unity 2020.1+)
            Transform[] allTransforms = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            if (allTransforms == null)
            {
                return new GameObjectInfo[0];
            }

            for (int i = 0; i < allTransforms.Length; i++)
            {
                Transform t = allTransforms[i];
                if (t == null || t.gameObject == null)
                {
                    continue;
                }

                GameObject go = t.gameObject;
                if (string.Equals(go.name, targetName, StringComparison.Ordinal))
                {
                    Transform parent = t.parent;
                    results.Add(new GameObjectInfo
                    {
                        name = go.name ?? string.Empty,
                        instanceId = go.GetInstanceID(),
                        activeInHierarchy = go.activeInHierarchy,
                        activeSelf = go.activeSelf,
                        parentName = (parent != null && parent.gameObject != null) ? (parent.gameObject.name ?? string.Empty) : string.Empty,
                        path = BuildHierarchyPath(t)
                    });
                }
            }

            return results.ToArray();
        }

        private static string BuildHierarchyPath(Transform transform)
        {
            if (transform == null)
            {
                return string.Empty;
            }

            List<string> segments = new List<string>();
            Transform current = transform;
            while (current != null)
            {
                segments.Add(current.name ?? string.Empty);
                current = current.parent;
            }
            segments.Reverse();
            return "/" + string.Join("/", segments.ToArray());
        }
    }
}

