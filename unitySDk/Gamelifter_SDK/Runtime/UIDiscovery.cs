using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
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
    /// Protocol 1.0 AND-match UI locator (<c>UnityUILocator</c>).
    /// </summary>
    [Serializable]
    public class UILocator
    {
        public string framework;
        public string automationId;
        public string path;
        public string name;
        public string text;
        public string type;
        public int instanceId;

        public bool IsEmpty()
        {
            return instanceId == 0
                && string.IsNullOrEmpty(framework)
                && string.IsNullOrEmpty(automationId)
                && string.IsNullOrEmpty(path)
                && string.IsNullOrEmpty(name)
                && string.IsNullOrEmpty(text)
                && string.IsNullOrEmpty(type);
        }
    }

    /// <summary>
    /// Protocol 1.0 UI element descriptor (<c>UnityUIElement</c>).
    /// </summary>
    [Serializable]
    public class ProtocolUIElement
    {
        public int instanceId;
        public string framework;
        public string automationId;
        public string path;
        public string name;
        public string type;
        public string text;
        public string value;
        public bool active;
        public bool interactable;
        public bool visible;
        public string[] actions;
    }

    /// <summary>
    /// Protocol 1.0 paginated UI discovery snapshot (<c>UnityUIPage</c>).
    /// </summary>
    [Serializable]
    public class ProtocolUIPage
    {
        public ProtocolUIElement[] elements;
        public int nextOffset;
        public bool hasMore;
        public string sessionId;
        public string snapshotId;
        public string capturedAt;
        public string applicationId;
        public string buildId;
        public string coverage;
        public bool complete;
        public bool truncated;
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

        /// <summary>
        /// Protocol 1.0 paginated UI discovery (<c>ui.find</c>).
        /// </summary>
        ProtocolUIPage FindProtocolUIElements(UILocator locator, int offset, string sessionId, string snapshotId);

        /// <summary>
        /// Protocol 1.0 single-element UI lookup (<c>ui.get</c>).
        /// </summary>
        ProtocolUIElement GetProtocolUIElement(UILocator locator);
    }

    /// <summary>
    /// Unity uGUI runtime implementation of <see cref="IUIDiscoveryProvider"/>.
    /// Executes on the Unity main thread and inspects live uGUI components:
    /// Button, Text, InputField, Toggle, Slider, and Dropdown.
    /// </summary>
    public class UnityUIDiscoveryProvider : IUIDiscoveryProvider
    {
        public const int DefaultPageSize = 50;
        public const string FrameworkUGUI = "ugui";
        public const string TypeButton = "Button";
        public const string TypeText = "Text";
        public const string TypeInputField = "InputField";
        public const string TypeTMPInputField = "TMP_InputField";
        public const string TypeToggle = "Toggle";
        public const string TypeSlider = "Slider";
        public const string TypeDropdown = "Dropdown";

        private readonly int _pageSize;
        private readonly Dictionary<string, ProtocolUIElement[]> _snapshotCache =
            new Dictionary<string, ProtocolUIElement[]>(StringComparer.Ordinal);
        private string _lastSnapshotKey;

        public UnityUIDiscoveryProvider(int pageSize = DefaultPageSize)
        {
            if (pageSize <= 0)
            {
                throw new ArgumentOutOfRangeException("pageSize", "pageSize must be positive.");
            }
            _pageSize = pageSize;
        }

        public ProtocolUIPage FindProtocolUIElements(UILocator locator, int offset, string sessionId, string snapshotId)
        {
            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException("offset", "offset must be non-negative.");
            }

            ProtocolUIElement[] matchedElements;
            string resolvedSnapshotId;

            if (!string.IsNullOrEmpty(snapshotId))
            {
                string cacheKey = (sessionId ?? string.Empty) + ":" + snapshotId;
                if (!_snapshotCache.TryGetValue(cacheKey, out matchedElements))
                {
                    throw new KeyNotFoundException("UI snapshot '" + snapshotId + "' was not found.");
                }
                resolvedSnapshotId = snapshotId;
            }
            else
            {
                matchedElements = CollectProtocolElements(locator).ToArray();
                resolvedSnapshotId = Guid.NewGuid().ToString("N");
                string cacheKey = (sessionId ?? string.Empty) + ":" + resolvedSnapshotId;
                if (!string.IsNullOrEmpty(_lastSnapshotKey) && _snapshotCache.Count >= 8)
                {
                    _snapshotCache.Remove(_lastSnapshotKey);
                }
                _snapshotCache[cacheKey] = matchedElements;
                _lastSnapshotKey = cacheKey;
            }

            int totalCount = matchedElements.Length;
            ProtocolUIElement[] pageElements;
            int nextOffset;
            bool hasMore;

            if (offset >= totalCount)
            {
                pageElements = new ProtocolUIElement[0];
                nextOffset = offset;
                hasMore = false;
            }
            else
            {
                int count = Math.Min(_pageSize, totalCount - offset);
                pageElements = new ProtocolUIElement[count];
                Array.Copy(matchedElements, offset, pageElements, 0, count);
                nextOffset = offset + count;
                hasMore = nextOffset < totalCount;
            }

            return new ProtocolUIPage
            {
                elements = pageElements,
                nextOffset = nextOffset,
                hasMore = hasMore,
                sessionId = sessionId ?? string.Empty,
                snapshotId = resolvedSnapshotId,
                capturedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                applicationId = SafeGetApplicationId(),
                buildId = SafeGetApplicationVersion(),
                coverage = "loaded-scenes",
                complete = !hasMore,
                truncated = false
            };
        }

        public ProtocolUIElement GetProtocolUIElement(UILocator locator)
        {
            if (locator == null || locator.IsEmpty())
            {
                throw new ArgumentException("UI locator must specify at least one search criterion.");
            }

            List<ProtocolUIElement> matches = CollectProtocolElements(locator);
            if (matches.Count == 0)
            {
                throw new KeyNotFoundException("No UI element matched the specified locator.");
            }
            if (matches.Count > 1)
            {
                throw new InvalidOperationException(
                    string.Format(CultureInfo.InvariantCulture, "Multiple UI elements ({0}) matched the specified locator.", matches.Count));
            }

            return matches[0];
        }

        private static List<ProtocolUIElement> CollectProtocolElements(UILocator locator)
        {
            var results = new List<ProtocolUIElement>();
            if (locator != null && !string.IsNullOrEmpty(locator.framework) &&
                !string.Equals(locator.framework, FrameworkUGUI, StringComparison.OrdinalIgnoreCase))
            {
                return results;
            }

            Transform[] allTransforms = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            if (allTransforms == null)
            {
                return results;
            }

            var candidates = new List<ProtocolUIElement>();
            for (int i = 0; i < allTransforms.Length; i++)
            {
                Transform t = allTransforms[i];
                if (t == null || t.gameObject == null)
                {
                    continue;
                }

                CollectProtocolElementsOnGameObject(t.gameObject, t, candidates);
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                if (MatchesLocator(candidates[i], locator))
                {
                    results.Add(candidates[i]);
                }
            }

            return results;
        }

        private static void CollectProtocolElementsOnGameObject(
            GameObject go,
            Transform t,
            List<ProtocolUIElement> results)
        {
            string hierarchyPath = BuildHierarchyPath(t);
            string goName = go.name ?? string.Empty;
            bool active = go.activeInHierarchy;

            Button btn = go.GetComponent<Button>();
            if (btn != null)
            {
                results.Add(new ProtocolUIElement
                {
                    instanceId = btn.GetInstanceID(),
                    framework = FrameworkUGUI,
                    automationId = string.Empty,
                    path = hierarchyPath,
                    name = goName,
                    type = TypeButton,
                    text = ExtractChildOrSelfText(go),
                    value = string.Empty,
                    active = active,
                    interactable = btn.IsInteractable(),
                    visible = active && btn.enabled,
                    actions = new[] { "ui.click" }
                });
            }

            Text txt = go.GetComponent<Text>();
            if (txt != null)
            {
                results.Add(new ProtocolUIElement
                {
                    instanceId = txt.GetInstanceID(),
                    framework = FrameworkUGUI,
                    automationId = string.Empty,
                    path = hierarchyPath,
                    name = goName,
                    type = TypeText,
                    text = txt.text ?? string.Empty,
                    value = string.Empty,
                    active = active,
                    interactable = true,
                    visible = active && txt.enabled,
                    actions = new string[0]
                });
            }

            InputField input = go.GetComponent<InputField>();
            if (input != null)
            {
                string inputText = input.text ?? string.Empty;
                results.Add(new ProtocolUIElement
                {
                    instanceId = input.GetInstanceID(),
                    framework = FrameworkUGUI,
                    automationId = string.Empty,
                    path = hierarchyPath,
                    name = goName,
                    type = TypeInputField,
                    text = inputText,
                    value = inputText,
                    active = active,
                    interactable = input.IsInteractable(),
                    visible = active && input.enabled,
                    actions = new[] { "ui.setText" }
                });
            }

            Component tmpInput = FindTmpInputField(go);
            if (tmpInput != null)
            {
                string tmpText = GetTmpInputFieldText(tmpInput);
                bool tmpEnabled = !(tmpInput is Behaviour b) || b.enabled;
                results.Add(new ProtocolUIElement
                {
                    instanceId = tmpInput.GetInstanceID(),
                    framework = FrameworkUGUI,
                    automationId = string.Empty,
                    path = hierarchyPath,
                    name = goName,
                    type = TypeTMPInputField,
                    text = tmpText,
                    value = tmpText,
                    active = active,
                    interactable = GetTmpInputFieldInteractable(tmpInput),
                    visible = active && tmpEnabled,
                    actions = new[] { "ui.setText" }
                });
            }

            Toggle toggle = go.GetComponent<Toggle>();
            if (toggle != null)
            {
                results.Add(new ProtocolUIElement
                {
                    instanceId = toggle.GetInstanceID(),
                    framework = FrameworkUGUI,
                    automationId = string.Empty,
                    path = hierarchyPath,
                    name = goName,
                    type = TypeToggle,
                    text = ExtractChildOrSelfText(go),
                    value = toggle.isOn ? "true" : "false",
                    active = active,
                    interactable = toggle.IsInteractable(),
                    visible = active && toggle.enabled,
                    actions = new[] { "ui.setValue" }
                });
            }

            Slider slider = go.GetComponent<Slider>();
            if (slider != null)
            {
                results.Add(new ProtocolUIElement
                {
                    instanceId = slider.GetInstanceID(),
                    framework = FrameworkUGUI,
                    automationId = string.Empty,
                    path = hierarchyPath,
                    name = goName,
                    type = TypeSlider,
                    text = string.Empty,
                    value = slider.value.ToString(CultureInfo.InvariantCulture),
                    active = active,
                    interactable = slider.IsInteractable(),
                    visible = active && slider.enabled,
                    actions = new[] { "ui.setValue" }
                });
            }

            Dropdown dropdown = go.GetComponent<Dropdown>();
            if (dropdown != null)
            {
                string selectedText = GetDropdownSelectedText(dropdown);
                results.Add(new ProtocolUIElement
                {
                    instanceId = dropdown.GetInstanceID(),
                    framework = FrameworkUGUI,
                    automationId = string.Empty,
                    path = hierarchyPath,
                    name = goName,
                    type = TypeDropdown,
                    text = selectedText,
                    value = dropdown.value.ToString(CultureInfo.InvariantCulture),
                    active = active,
                    interactable = dropdown.IsInteractable(),
                    visible = active && dropdown.enabled,
                    actions = new[] { "ui.setValue" }
                });
            }
        }

        private static bool MatchesLocator(ProtocolUIElement element, UILocator locator)
        {
            if (locator == null || locator.IsEmpty())
            {
                return true;
            }

            if (locator.instanceId != 0 && element.instanceId != locator.instanceId)
            {
                return false;
            }
            if (!string.IsNullOrEmpty(locator.framework) &&
                !string.Equals(element.framework, locator.framework, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(locator.automationId) &&
                !string.Equals(element.automationId, locator.automationId, StringComparison.Ordinal))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(locator.path) &&
                !string.Equals(element.path, locator.path, StringComparison.Ordinal))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(locator.name) &&
                !string.Equals(element.name, locator.name, StringComparison.Ordinal))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(locator.text) &&
                !string.Equals(element.text, locator.text, StringComparison.Ordinal))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(locator.type))
            {
                string normalizedType = NormalizeSupportedType(locator.type);
                string targetType = normalizedType ?? locator.type;
                if (!string.Equals(element.type, targetType, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private static string SafeGetApplicationId()
        {
            try
            {
                return Application.identifier ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string SafeGetApplicationVersion()
        {
            try
            {
                return Application.version ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static readonly string[] SupportedTypes = new string[]
        {
            TypeButton,
            TypeText,
            TypeInputField,
            TypeTMPInputField,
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

            if (canonicalFilter == null || canonicalFilter == TypeTMPInputField)
            {
                Component tmpInput = FindTmpInputField(go);
                if (tmpInput != null)
                {
                    results.Add(CreateElementInfo(go, t, tmpInput.GetInstanceID(), TypeTMPInputField, GetTmpInputFieldInteractable(tmpInput), GetTmpInputFieldText(tmpInput)));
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

        internal static Component FindTmpInputField(GameObject go)
        {
            if (go == null)
            {
                return null;
            }

            Component[] components = go.GetComponents<Component>();
            if (components == null)
            {
                return null;
            }

            for (int i = 0; i < components.Length; i++)
            {
                Component comp = components[i];
                if (comp != null && string.Equals(comp.GetType().FullName, "TMPro.TMP_InputField", StringComparison.Ordinal))
                {
                    return comp;
                }
            }
            return null;
        }

        internal static string GetTmpInputFieldText(Component tmpInput)
        {
            if (tmpInput == null)
            {
                return string.Empty;
            }

            PropertyInfo textProp = tmpInput.GetType().GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
            if (textProp != null)
            {
                object val = textProp.GetValue(tmpInput, null);
                return val as string ?? string.Empty;
            }
            return string.Empty;
        }

        internal static bool GetTmpInputFieldInteractable(Component tmpInput)
        {
            if (tmpInput == null)
            {
                return false;
            }

            MethodInfo isInteractableMethod = tmpInput.GetType().GetMethod("IsInteractable", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (isInteractableMethod != null)
            {
                object result = isInteractableMethod.Invoke(tmpInput, null);
                if (result is bool b)
                {
                    return b;
                }
            }
            return true;
        }
    }
}

