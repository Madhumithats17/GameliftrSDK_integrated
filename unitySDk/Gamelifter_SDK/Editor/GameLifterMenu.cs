using UnityEditor;
using UnityEngine;

namespace GameLifter.SDK.Editor
{
    /// <summary>
    /// Provides Unity Editor menu shortcuts for adding and inspecting the GameLifter SDK in a scene.
    /// </summary>
    public static class GameLifterMenu
    {
        [MenuItem("GameLifter/Create SDK Object in Scene")]
        public static void CreateSDKObjectInScene()
        {
            GameLifterSDK existing = Object.FindObjectOfType<GameLifterSDK>();
            if (existing != null)
            {
                Selection.activeGameObject = existing.gameObject;
                Debug.Log("[GameLifterSDK] Selected existing GameLifterSDK object in scene.");
                return;
            }

            GameObject go = new GameObject("GameLifterSDK");
            go.AddComponent<GameLifterSDK>();
            Undo.RegisterCreatedObjectUndo(go, "Create GameLifterSDK");
            Selection.activeGameObject = go;
            Debug.Log("[GameLifterSDK] Created GameLifterSDK object in scene.");
        }
    }
}

