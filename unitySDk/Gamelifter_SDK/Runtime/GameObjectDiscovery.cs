using System;
using System.Collections.Generic;
using UnityEngine;

namespace GameLifter.SDK
{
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
    }

    /// <summary>
    /// Unity runtime implementation of <see cref="IGameObjectDiscoveryProvider"/>.
    /// Executes on the Unity main thread and inspects live Transform/GameObject hierarchies.
    /// </summary>
    public class UnityGameObjectDiscoveryProvider : IGameObjectDiscoveryProvider
    {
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

