using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;

namespace GameLifter.SDK
{
    /// <summary>
    /// Serializable data transfer object representing a discovered Unity UI (uGUI) element.
    /// Contains lightweight, JsonUtility-compatible metadata suitable for external automation clients.
    /// Never serializes raw Unity UI components or GameObjects.
    /// </summary>
    [Serializable]
    public class UIElementInfo
    {
        public string name;
        public string elementType;
        public int instanceId;
        public int gameObjectInstanceId;
        public string path;
        public string parentName;
        public bool activeInHierarchy;
        public bool activeSelf;
        public bool interactable;
        public string text;
        public float x;
        public float y;
        public float width;
        public float height;
    }

    /// <summary>
    /// Provider interface that separates Unity UI element discovery mechanics from
    /// WebSocket transport and JSON command routing.
    /// </summary>
    public interface IUIDiscoveryProvider
    {
        /// <summary>
        /// Returns true if the specified UI element type filter is supported by this provider.
        /// </summary>
        bool IsSupportedElementType(string elementType);

        /// <summary>
        /// Searches for supported UI elements matching the specified GameObject name
        /// and optional element type filter (e.g., "Button", "Text", "InputField", "Toggle", "Slider", "Dropdown").
        /// </summary>
        UIElementInfo[] FindUIElements(string name, string elementTypeFilter = null);
    }

    /// <summary>
    /// Unity uGUI runtime implementation of <see cref="IUIDiscoveryProvider"/>.
    /// Executes on the Unity main thread and inspects live uGUI components:
    /// Button, Text, InputField, Toggle, Slider, and Dropdown.
    /// </summary>
    public class UnityUIDiscoveryProvider : IUIDiscoveryProvider
    {
        public const string TypeButton = "Button";
        public const string TypeText = "Text";
        public const string TypeInputField = "InputField";
        public const string TypeToggle = "Toggle";
        public const string TypeSlider = "Slider";
        public const string TypeDropdown = "Dropdown";

        private static readonly string[] SupportedTypes = new string[]
        {
            TypeButton,
            TypeText,
            TypeInputField,
            TypeToggle,
            TypeSlider,
            TypeDropdown
        };

        public bool IsSupportedElementType(string elementType)
        {
            if (string.IsNullOrWhiteSpace(elementType))
            {
                return true;
            }
            return NormalizeSupportedType(elementType) != null;
        }

        /// <summary>
        /// Normalizes a requested UI type string (e.g., "button", "UnityEngine.UI.Button", "InputField")
        /// to its canonical type name, or returns null if unsupported.
        /// </summary>
        public static string NormalizeSupportedType(string rawType)
        {
            if (string.IsNullOrWhiteSpace(rawType))
            {
                return null;
            }

            string trimmed = rawType.Trim();
            int lastDot = trimmed.LastIndexOf('.');
            if (lastDot >= 0 && lastDot < trimmed.Length - 1)
            {
                trimmed = trimmed.Substring(lastDot + 1);
            }

            for (int i = 0; i < SupportedTypes.Length; i++)
            {
                if (string.Equals(SupportedTypes[i], trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return SupportedTypes[i];
                }
            }

            return null;
        }

        public UIElementInfo[] FindUIElements(string name, string elementTypeFilter = null)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return new UIElementInfo[0];
            }

            string targetName = name.Trim();
            string canonicalFilter = null;

            if (!string.IsNullOrWhiteSpace(elementTypeFilter))
            {
                canonicalFilter = NormalizeSupportedType(elementTypeFilter);
                if (canonicalFilter == null)
                {
                    throw new ArgumentException(
                        string.Format("Unsupported UI element type '{0}'. Supported types: Button, Text, InputField, Toggle, Slider, Dropdown.", elementTypeFilter.Trim()));
                }
            }

            List<UIElementInfo> results = new List<UIElementInfo>();

            Transform[] allTransforms = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            if (allTransforms == null)
            {
                return new UIElementInfo[0];
            }

            for (int i = 0; i < allTransforms.Length; i++)
            {
                Transform t = allTransforms[i];
                if (t == null || t.gameObject == null)
                {
                    continue;
                }

                GameObject go = t.gameObject;
                if (!string.Equals(go.name, targetName, StringComparison.Ordinal))
                {
                    continue;
                }

                CollectMatchingElementsOnGameObject(go, t, canonicalFilter, results);
            }

            return results.ToArray();
        }

        private static void CollectMatchingElementsOnGameObject(
            GameObject go,
            Transform t,
            string canonicalFilter,
            List<UIElementInfo> results)
        {
            if (canonicalFilter == null || canonicalFilter == TypeButton)
            {
                Button btn = go.GetComponent<Button>();
                if (btn != null)
                {
                    string btnText = ExtractChildOrSelfText(go);
                    results.Add(CreateElementInfo(go, t, btn.GetInstanceID(), TypeButton, btn.IsInteractable(), btnText));
                }
            }

            if (canonicalFilter == null || canonicalFilter == TypeText)
            {
                Text txt = go.GetComponent<Text>();
                if (txt != null)
                {
                    results.Add(CreateElementInfo(go, t, txt.GetInstanceID(), TypeText, true, txt.text ?? string.Empty));
                }
            }

            if (canonicalFilter == null || canonicalFilter == TypeInputField)
            {
                InputField input = go.GetComponent<InputField>();
                if (input != null)
                {
                    results.Add(CreateElementInfo(go, t, input.GetInstanceID(), TypeInputField, input.IsInteractable(), input.text ?? string.Empty));
                }
            }

            if (canonicalFilter == null || canonicalFilter == TypeToggle)
            {
                Toggle toggle = go.GetComponent<Toggle>();
                if (toggle != null)
                {
                    string toggleState = toggle.isOn ? "true" : "false";
                    results.Add(CreateElementInfo(go, t, toggle.GetInstanceID(), TypeToggle, toggle.IsInteractable(), toggleState));
                }
            }

            if (canonicalFilter == null || canonicalFilter == TypeSlider)
            {
                Slider slider = go.GetComponent<Slider>();
                if (slider != null)
                {
                    string sliderValue = slider.value.ToString(CultureInfo.InvariantCulture);
                    results.Add(CreateElementInfo(go, t, slider.GetInstanceID(), TypeSlider, slider.IsInteractable(), sliderValue));
                }
            }

            if (canonicalFilter == null || canonicalFilter == TypeDropdown)
            {
                Dropdown dropdown = go.GetComponent<Dropdown>();
                if (dropdown != null)
                {
                    string selectedText = GetDropdownSelectedText(dropdown);
                    results.Add(CreateElementInfo(go, t, dropdown.GetInstanceID(), TypeDropdown, dropdown.IsInteractable(), selectedText));
                }
            }
        }

        private static string ExtractChildOrSelfText(GameObject go)
        {
            Text selfText = go.GetComponent<Text>();
            if (selfText != null && !string.IsNullOrEmpty(selfText.text))
            {
                return selfText.text;
            }

            Text childText = go.GetComponentInChildren<Text>(true);
            if (childText != null && !string.IsNullOrEmpty(childText.text))
            {
                return childText.text;
            }

            return string.Empty;
        }

        private static string GetDropdownSelectedText(Dropdown dropdown)
        {
            if (dropdown.captionText != null && !string.IsNullOrEmpty(dropdown.captionText.text))
            {
                return dropdown.captionText.text;
            }

            if (dropdown.options != null && dropdown.value >= 0 && dropdown.value < dropdown.options.Count)
            {
                Dropdown.OptionData opt = dropdown.options[dropdown.value];
                if (opt != null && opt.text != null)
                {
                    return opt.text;
                }
            }

            return dropdown.value.ToString(CultureInfo.InvariantCulture);
        }

        private static UIElementInfo CreateElementInfo(
            GameObject go,
            Transform t,
            int componentInstanceId,
            string elementType,
            bool interactable,
            string textContent)
        {
            float posX = 0f;
            float posY = 0f;
            float width = 0f;
            float height = 0f;

            RectTransform rt = go.GetComponent<RectTransform>();
            if (rt != null)
            {
                Vector2 anchored = rt.anchoredPosition;
                Rect rect = rt.rect;
                posX = anchored.x;
                posY = anchored.y;
                width = rect.width;
                height = rect.height;
            }
            else if (t != null)
            {
                Vector3 pos = t.position;
                posX = pos.x;
                posY = pos.y;
            }

            Transform parent = t != null ? t.parent : null;
            return new UIElementInfo
            {
                name = go.name ?? string.Empty,
                elementType = elementType,
                instanceId = componentInstanceId,
                gameObjectInstanceId = go.GetInstanceID(),
                path = BuildHierarchyPath(t),
                parentName = (parent != null && parent.gameObject != null) ? (parent.gameObject.name ?? string.Empty) : string.Empty,
                activeInHierarchy = go.activeInHierarchy,
                activeSelf = go.activeSelf,
                interactable = interactable,
                text = textContent ?? string.Empty,
                x = posX,
                y = posY,
                width = width,
                height = height
            };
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

