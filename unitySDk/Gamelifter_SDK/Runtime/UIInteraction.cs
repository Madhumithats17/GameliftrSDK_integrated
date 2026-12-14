using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;

namespace GameLifter.SDK
{
    /// <summary>
    /// Represents the outcome of a UI interaction request executed on the Unity main thread.
    /// Note: Instance IDs are Unity runtime identifiers and may change between game sessions.
    /// A successful result indicates the SDK invoked or applied the requested UI operation on the component;
    /// it does not guarantee that the game transitioned to a new gameplay state.
    /// </summary>
    [Serializable]
    public class UIInteractionOutcome
    {
        public bool success;
        public string operation;
        public string target;
        public int instanceId;
        public string path;
        public string message;
        public string error;

        public static UIInteractionOutcome CreateSuccess(string operation, string target, int instanceId, string path, string message)
        {
            return new UIInteractionOutcome
            {
                success = true,
                operation = operation ?? string.Empty,
                target = target ?? string.Empty,
                instanceId = instanceId,
                path = path ?? string.Empty,
                message = message ?? string.Empty,
                error = string.Empty
            };
        }

        public static UIInteractionOutcome CreateFailure(string operation, string target, int instanceId, string path, string errorMessage)
        {
            return new UIInteractionOutcome
            {
                success = false,
                operation = operation ?? string.Empty,
                target = target ?? string.Empty,
                instanceId = instanceId,
                path = path ?? string.Empty,
                message = string.Empty,
                error = errorMessage ?? "UI interaction failed."
            };
        }
    }

    /// <summary>
    /// Delegate signature for game-registered UI actions invoked via <c>ui.invoke</c>.
    /// Executes on the Unity main thread for a specific registered target UI element.
    /// </summary>
    public delegate UIInteractionOutcome UIActionHandler(int instanceId, string path, string action, string argumentsJson);

    /// <summary>
    /// Provider interface that separates Unity UI interaction execution from
    /// WebSocket transport and JSON command routing.
    /// </summary>
    public interface IUIInteractionProvider
    {
        /// <summary>
        /// Executes a validated UI operation ("click", "set_text", "set_value") on a target UI element
        /// identified by its runtime instanceId (component or GameObject instanceId) and/or hierarchy path.
        /// </summary>
        UIInteractionOutcome ExecuteInteraction(int instanceId, string path, string operation, string value);

        /// <summary>
        /// Invokes an explicitly registered custom UI action (<c>ui.invoke</c>) on a target UI element.
        /// </summary>
        UIInteractionOutcome InvokeAction(int instanceId, string path, string action, string argumentsJson);
    }

    /// <summary>
    /// Unity uGUI runtime implementation of <see cref="IUIInteractionProvider"/>.
    /// Executes strictly on the Unity main thread and supports only explicitly allowed operations:
    /// - Button: "click"
    /// - InputField: "set_text"
    /// - Toggle: "set_value" (boolean)
    /// - Slider: "set_value" (float within [minValue, maxValue])
    /// - Dropdown: "set_value" (int index within [0, options.Count - 1])
    /// Never uses arbitrary reflection or arbitrary method invocation.
    /// </summary>
    public class UnityUIInteractionProvider : IUIInteractionProvider
    {
        public const string OpClick = "click";
        public const string OpSetText = "set_text";
        public const string OpSetValue = "set_value";
        public const string OpInvoke = "invoke";

        private readonly object _actionLock = new object();
        private readonly Dictionary<string, UIActionHandler> _registeredActions =
            new Dictionary<string, UIActionHandler>(StringComparer.Ordinal);

        /// <summary>
        /// Registers an explicit custom UI action handler scoped to a specific component or GameObject instanceId.
        /// </summary>
        public void RegisterAction(int instanceId, string actionName, UIActionHandler handler)
        {
            if (instanceId == 0)
            {
                throw new ArgumentException("instanceId must be non-zero.", "instanceId");
            }
            if (handler == null)
            {
                throw new ArgumentNullException("handler");
            }
            string normalizedAction = ValidateActionName(actionName);
            string key = BuildInstanceActionKey(instanceId, normalizedAction);
            lock (_actionLock)
            {
                if (_registeredActions.ContainsKey(key))
                {
                    throw new InvalidOperationException("Action '" + normalizedAction + "' is already registered for instanceId " + instanceId + ".");
                }
                _registeredActions[key] = handler;
            }
        }

        /// <summary>
        /// Registers an explicit custom UI action handler scoped to a specific hierarchy path.
        /// </summary>
        public void RegisterAction(string hierarchyPath, string actionName, UIActionHandler handler)
        {
            if (string.IsNullOrWhiteSpace(hierarchyPath))
            {
                throw new ArgumentException("hierarchyPath cannot be null or empty.", "hierarchyPath");
            }
            if (handler == null)
            {
                throw new ArgumentNullException("handler");
            }
            string normalizedAction = ValidateActionName(actionName);
            string key = BuildPathActionKey(hierarchyPath.Trim(), normalizedAction);
            lock (_actionLock)
            {
                if (_registeredActions.ContainsKey(key))
                {
                    throw new InvalidOperationException("Action '" + normalizedAction + "' is already registered for path '" + hierarchyPath.Trim() + "'.");
                }
                _registeredActions[key] = handler;
            }
        }

        /// <summary>
        /// Unregisters a custom UI action handler for a specific instanceId.
        /// </summary>
        public bool UnregisterAction(int instanceId, string actionName)
        {
            if (instanceId == 0 || string.IsNullOrWhiteSpace(actionName))
            {
                return false;
            }
            string key = BuildInstanceActionKey(instanceId, actionName.Trim());
            lock (_actionLock)
            {
                return _registeredActions.Remove(key);
            }
        }

        /// <summary>
        /// Unregisters a custom UI action handler for a specific hierarchy path.
        /// </summary>
        public bool UnregisterAction(string hierarchyPath, string actionName)
        {
            if (string.IsNullOrWhiteSpace(hierarchyPath) || string.IsNullOrWhiteSpace(actionName))
            {
                return false;
            }
            string key = BuildPathActionKey(hierarchyPath.Trim(), actionName.Trim());
            lock (_actionLock)
            {
                return _registeredActions.Remove(key);
            }
        }

        public UIInteractionOutcome InvokeAction(int instanceId, string path, string action, string argumentsJson)
        {
            string normalizedPath = string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim();
            string normalizedAction = string.IsNullOrWhiteSpace(action) ? string.Empty : action.Trim();
            string targetDesc = FormatTargetDescription(instanceId, normalizedPath);

            if (instanceId == 0 && string.IsNullOrEmpty(normalizedPath))
            {
                return UIInteractionOutcome.CreateFailure(
                    OpInvoke,
                    targetDesc,
                    instanceId,
                    normalizedPath,
                    "Missing target identifier: provide a valid 'instanceId' or hierarchy 'path'.");
            }

            if (string.IsNullOrEmpty(normalizedAction))
            {
                return UIInteractionOutcome.CreateFailure(
                    OpInvoke,
                    targetDesc,
                    instanceId,
                    normalizedPath,
                    "Missing required 'action' field.");
            }

            ResolvedTarget resolved = ResolveTarget(instanceId, normalizedPath);
            if (resolved.GameObject == null)
            {
                return UIInteractionOutcome.CreateFailure(
                    OpInvoke,
                    targetDesc,
                    instanceId,
                    normalizedPath,
                    string.Format("Target UI element not found ({0}).", targetDesc));
            }

            GameObject go = resolved.GameObject;
            string resolvedPath = resolved.HierarchyPath;
            int reportInstanceId = resolved.MatchedComponent != null
                ? resolved.MatchedComponent.GetInstanceID()
                : (instanceId != 0 ? instanceId : go.GetInstanceID());
            targetDesc = FormatTargetDescription(reportInstanceId, resolvedPath);

            if (!go.activeInHierarchy)
            {
                return UIInteractionOutcome.CreateFailure(
                    OpInvoke,
                    targetDesc,
                    reportInstanceId,
                    resolvedPath,
                    string.Format("Target UI element '{0}' ({1}) is inactive in the scene hierarchy.", go.name, resolvedPath));
            }

            Selectable selectable = (resolved.MatchedComponent as Selectable) ?? go.GetComponent<Selectable>();
            if (selectable != null && !selectable.IsInteractable())
            {
                return UIInteractionOutcome.CreateFailure(
                    OpInvoke,
                    targetDesc,
                    reportInstanceId,
                    resolvedPath,
                    string.Format("Target UI element '{0}' ({1}) is not interactable.", go.name, resolvedPath));
            }

            UIActionHandler handler = FindRegisteredAction(reportInstanceId, go.GetInstanceID(), resolvedPath, normalizedAction);
            if (handler == null)
            {
                return UIInteractionOutcome.CreateFailure(
                    OpInvoke,
                    targetDesc,
                    reportInstanceId,
                    resolvedPath,
                    string.Format("Action '{0}' is not registered for UI element '{1}' ({2}).", normalizedAction, go.name, resolvedPath));
            }

            UIInteractionOutcome outcome = handler(reportInstanceId, resolvedPath, normalizedAction, argumentsJson ?? "{}");
            if (outcome == null)
            {
                return UIInteractionOutcome.CreateFailure(
                    OpInvoke,
                    targetDesc,
                    reportInstanceId,
                    resolvedPath,
                    string.Format("Registered action '{0}' returned a null outcome.", normalizedAction));
            }

            return outcome;
        }

        private UIActionHandler FindRegisteredAction(int componentOrTargetId, int gameObjectId, string resolvedPath, string actionName)
        {
            lock (_actionLock)
            {
                if (componentOrTargetId != 0 && _registeredActions.TryGetValue(BuildInstanceActionKey(componentOrTargetId, actionName), out UIActionHandler byCompId))
                {
                    return byCompId;
                }
                if (gameObjectId != 0 && gameObjectId != componentOrTargetId && _registeredActions.TryGetValue(BuildInstanceActionKey(gameObjectId, actionName), out UIActionHandler byGoId))
                {
                    return byGoId;
                }
                if (!string.IsNullOrEmpty(resolvedPath) && _registeredActions.TryGetValue(BuildPathActionKey(resolvedPath, actionName), out UIActionHandler byPath))
                {
                    return byPath;
                }
            }
            return null;
        }

        private static string ValidateActionName(string actionName)
        {
            return CustomCommandRegistry.ValidateAndNormalizeCommandName(actionName);
        }

        private static string BuildInstanceActionKey(int instanceId, string actionName)
        {
            return "id:" + instanceId.ToString(CultureInfo.InvariantCulture) + ":" + actionName;
        }

        private static string BuildPathActionKey(string path, string actionName)
        {
            return "path:" + path + ":" + actionName;
        }

        public UIInteractionOutcome ExecuteInteraction(int instanceId, string path, string operation, string value)
        {
            string normalizedPath = string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim();
            string normalizedOp = string.IsNullOrWhiteSpace(operation) ? string.Empty : operation.Trim().ToLowerInvariant();
            string targetDesc = FormatTargetDescription(instanceId, normalizedPath);

            if (instanceId == 0 && string.IsNullOrEmpty(normalizedPath))
            {
                return UIInteractionOutcome.CreateFailure(
                    normalizedOp,
                    targetDesc,
                    instanceId,
                    normalizedPath,
                    "Missing target identifier: provide a valid 'instanceId' or hierarchy 'path'.");
            }

            if (string.IsNullOrEmpty(normalizedOp))
            {
                return UIInteractionOutcome.CreateFailure(
                    normalizedOp,
                    targetDesc,
                    instanceId,
                    normalizedPath,
                    "Missing 'operation' field. Supported operations: click, set_text, set_value.");
            }

            if (normalizedOp != OpClick && normalizedOp != OpSetText && normalizedOp != OpSetValue)
            {
                return UIInteractionOutcome.CreateFailure(
                    normalizedOp,
                    targetDesc,
                    instanceId,
                    normalizedPath,
                    string.Format("Unsupported operation '{0}'. Supported operations: click, set_text, set_value.", operation.Trim()));
            }

            ResolvedTarget resolved = ResolveTarget(instanceId, normalizedPath);
            if (resolved.GameObject == null)
            {
                return UIInteractionOutcome.CreateFailure(
                    normalizedOp,
                    targetDesc,
                    instanceId,
                    normalizedPath,
                    string.Format("Target UI element not found ({0}). Note: instanceId is a runtime identifier and may change between sessions.", targetDesc));
            }

            GameObject go = resolved.GameObject;
            string resolvedPath = resolved.HierarchyPath;
            int reportInstanceId = resolved.MatchedComponent != null
                ? resolved.MatchedComponent.GetInstanceID()
                : (instanceId != 0 ? instanceId : go.GetInstanceID());
            targetDesc = FormatTargetDescription(reportInstanceId, resolvedPath);

            if (!go.activeInHierarchy)
            {
                return UIInteractionOutcome.CreateFailure(
                    normalizedOp,
                    targetDesc,
                    reportInstanceId,
                    resolvedPath,
                    string.Format("Target UI element '{0}' ({1}) is inactive in the scene hierarchy.", go.name, resolvedPath));
            }

            if (normalizedOp == OpClick)
            {
                return ExecuteButtonClick(go, resolved.MatchedComponent as Button, reportInstanceId, resolvedPath, targetDesc);
            }
            else if (normalizedOp == OpSetText)
            {
                return ExecuteInputFieldSetText(go, resolved.MatchedComponent, value, reportInstanceId, resolvedPath, targetDesc);
            }
            else // OpSetValue
            {
                return ExecuteSetValue(go, resolved.MatchedComponent, value, reportInstanceId, resolvedPath, targetDesc);
            }
        }

        private static UIInteractionOutcome ExecuteButtonClick(
            GameObject go,
            Button matchedButton,
            int reportInstanceId,
            string resolvedPath,
            string targetDesc)
        {
            Button button = matchedButton != null ? matchedButton : go.GetComponent<Button>();
            if (button == null)
            {
                return UIInteractionOutcome.CreateFailure(
                    OpClick,
                    targetDesc,
                    reportInstanceId,
                    resolvedPath,
                    string.Format("Operation 'click' requires a Button component, but none is available on '{0}' ({1}).", go.name, resolvedPath));
            }

            int btnId = button.GetInstanceID();
            targetDesc = FormatTargetDescription(btnId, resolvedPath);

            if (!button.IsInteractable())
            {
                return UIInteractionOutcome.CreateFailure(
                    OpClick,
                    targetDesc,
                    btnId,
                    resolvedPath,
                    string.Format("Target Button '{0}' ({1}) is not interactable.", go.name, resolvedPath));
            }

            if (button.onClick == null)
            {
                return UIInteractionOutcome.CreateFailure(
                    OpClick,
                    targetDesc,
                    btnId,
                    resolvedPath,
                    string.Format("Target Button '{0}' ({1}) has no onClick event initialized.", go.name, resolvedPath));
            }

            button.onClick.Invoke();
            return UIInteractionOutcome.CreateSuccess(
                OpClick,
                targetDesc,
                btnId,
                resolvedPath,
                string.Format("Invoked click on Button '{0}' ({1}).", go.name, resolvedPath));
        }

        private static UIInteractionOutcome ExecuteInputFieldSetText(
            GameObject go,
            Component matchedComponent,
            string value,
            int reportInstanceId,
            string resolvedPath,
            string targetDesc)
        {
            InputField inputField = (matchedComponent as InputField) ?? (matchedComponent == null ? go.GetComponent<InputField>() : null);
            if (inputField != null)
            {
                int inputId = inputField.GetInstanceID();
                targetDesc = FormatTargetDescription(inputId, resolvedPath);

                if (value == null)
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetText,
                        targetDesc,
                        inputId,
                        resolvedPath,
                        "Operation 'set_text' requires a non-null string 'value' field.");
                }

                if (!inputField.IsInteractable())
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetText,
                        targetDesc,
                        inputId,
                        resolvedPath,
                        string.Format("Target InputField '{0}' ({1}) is not interactable.", go.name, resolvedPath));
                }

                inputField.text = value;
                return UIInteractionOutcome.CreateSuccess(
                    OpSetText,
                    targetDesc,
                    inputId,
                    resolvedPath,
                    string.Format("Set text on InputField '{0}' ({1}).", go.name, resolvedPath));
            }

            Component tmpInput = IsTmpInputField(matchedComponent)
                ? matchedComponent
                : (matchedComponent == null ? UnityUIDiscoveryProvider.FindTmpInputField(go) : null);

            if (tmpInput == null)
            {
                return UIInteractionOutcome.CreateFailure(
                    OpSetText,
                    targetDesc,
                    reportInstanceId,
                    resolvedPath,
                    string.Format("Operation 'set_text' requires an InputField or TMP_InputField component, but none is available on '{0}' ({1}).", go.name, resolvedPath));
            }

            int tmpId = tmpInput.GetInstanceID();
            targetDesc = FormatTargetDescription(tmpId, resolvedPath);

            if (value == null)
            {
                return UIInteractionOutcome.CreateFailure(
                    OpSetText,
                    targetDesc,
                    tmpId,
                    resolvedPath,
                    "Operation 'set_text' requires a non-null string 'value' field.");
            }

            if (!UnityUIDiscoveryProvider.GetTmpInputFieldInteractable(tmpInput))
            {
                return UIInteractionOutcome.CreateFailure(
                    OpSetText,
                    targetDesc,
                    tmpId,
                    resolvedPath,
                    string.Format("Target TMP_InputField '{0}' ({1}) is not interactable.", go.name, resolvedPath));
            }

            PropertyInfo textProp = tmpInput.GetType().GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
            if (textProp == null || !textProp.CanWrite)
            {
                return UIInteractionOutcome.CreateFailure(
                    OpSetText,
                    targetDesc,
                    tmpId,
                    resolvedPath,
                    string.Format("TMP_InputField '{0}' ({1}) does not expose a writable text property.", go.name, resolvedPath));
            }

            textProp.SetValue(tmpInput, value, null);
            return UIInteractionOutcome.CreateSuccess(
                OpSetText,
                targetDesc,
                tmpId,
                resolvedPath,
                string.Format("Set text on TMP_InputField '{0}' ({1}).", go.name, resolvedPath));
        }

        private static bool IsTmpInputField(Component component)
        {
            return component != null && string.Equals(component.GetType().FullName, "TMPro.TMP_InputField", StringComparison.Ordinal);
        }

        private static UIInteractionOutcome ExecuteSetValue(
            GameObject go,
            Component matchedComponent,
            string rawValue,
            int reportInstanceId,
            string resolvedPath,
            string targetDesc)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                return UIInteractionOutcome.CreateFailure(
                    OpSetValue,
                    targetDesc,
                    reportInstanceId,
                    resolvedPath,
                    "Operation 'set_value' requires a non-empty 'value' field.");
            }

            // 1. Check if target is a Toggle
            Toggle toggle = (matchedComponent as Toggle) ?? (matchedComponent == null ? go.GetComponent<Toggle>() : null);
            if (toggle != null)
            {
                int toggleId = toggle.GetInstanceID();
                targetDesc = FormatTargetDescription(toggleId, resolvedPath);

                if (!toggle.IsInteractable())
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetValue,
                        targetDesc,
                        toggleId,
                        resolvedPath,
                        string.Format("Target Toggle '{0}' ({1}) is not interactable.", go.name, resolvedPath));
                }

                bool parsedBool;
                if (!bool.TryParse(rawValue.Trim(), out parsedBool))
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetValue,
                        targetDesc,
                        toggleId,
                        resolvedPath,
                        string.Format("Invalid boolean value '{0}' for Toggle '{1}'. Expected 'true' or 'false'.", rawValue, go.name));
                }

                toggle.isOn = parsedBool;
                return UIInteractionOutcome.CreateSuccess(
                    OpSetValue,
                    targetDesc,
                    toggleId,
                    resolvedPath,
                    string.Format("Set Toggle '{0}' ({1}) isOn to {2}.", go.name, resolvedPath, parsedBool ? "true" : "false"));
            }

            // 2. Check if target is a Slider
            Slider slider = (matchedComponent as Slider) ?? (matchedComponent == null ? go.GetComponent<Slider>() : null);
            if (slider != null)
            {
                int sliderId = slider.GetInstanceID();
                targetDesc = FormatTargetDescription(sliderId, resolvedPath);

                if (!slider.IsInteractable())
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetValue,
                        targetDesc,
                        sliderId,
                        resolvedPath,
                        string.Format("Target Slider '{0}' ({1}) is not interactable.", go.name, resolvedPath));
                }

                float parsedFloat;
                if (!float.TryParse(rawValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsedFloat) ||
                    float.IsNaN(parsedFloat) || float.IsInfinity(parsedFloat))
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetValue,
                        targetDesc,
                        sliderId,
                        resolvedPath,
                        string.Format("Invalid numeric value '{0}' for Slider '{1}'.", rawValue, go.name));
                }

                if (parsedFloat < slider.minValue || parsedFloat > slider.maxValue)
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetValue,
                        targetDesc,
                        sliderId,
                        resolvedPath,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Slider value {0} is out of allowed range [{1}, {2}] for Slider '{3}'.",
                            parsedFloat,
                            slider.minValue,
                            slider.maxValue,
                            go.name));
                }

                if (slider.wholeNumbers && Math.Abs(parsedFloat - Math.Round(parsedFloat)) > 0.0001f)
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetValue,
                        targetDesc,
                        sliderId,
                        resolvedPath,
                        string.Format(CultureInfo.InvariantCulture, "Slider '{0}' requires whole-number values (received {1}).", go.name, parsedFloat));
                }

                slider.value = parsedFloat;
                return UIInteractionOutcome.CreateSuccess(
                    OpSetValue,
                    targetDesc,
                    sliderId,
                    resolvedPath,
                    string.Format(CultureInfo.InvariantCulture, "Set Slider '{0}' ({1}) value to {2}.", go.name, resolvedPath, parsedFloat));
            }

            // 3. Check if target is a Dropdown
            Dropdown dropdown = (matchedComponent as Dropdown) ?? (matchedComponent == null ? go.GetComponent<Dropdown>() : null);
            if (dropdown != null)
            {
                int dropdownId = dropdown.GetInstanceID();
                targetDesc = FormatTargetDescription(dropdownId, resolvedPath);

                if (!dropdown.IsInteractable())
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetValue,
                        targetDesc,
                        dropdownId,
                        resolvedPath,
                        string.Format("Target Dropdown '{0}' ({1}) is not interactable.", go.name, resolvedPath));
                }

                int parsedIndex;
                if (!int.TryParse(rawValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedIndex))
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetValue,
                        targetDesc,
                        dropdownId,
                        resolvedPath,
                        string.Format("Invalid integer option index '{0}' for Dropdown '{1}'.", rawValue, go.name));
                }

                int optionCount = dropdown.options != null ? dropdown.options.Count : 0;
                if (parsedIndex < 0 || parsedIndex >= optionCount)
                {
                    return UIInteractionOutcome.CreateFailure(
                        OpSetValue,
                        targetDesc,
                        dropdownId,
                        resolvedPath,
                        string.Format("Dropdown option index {0} is out of valid range [0..{1}] for Dropdown '{2}'.", parsedIndex, optionCount - 1, go.name));
                }

                dropdown.value = parsedIndex;
                dropdown.RefreshShownValue();
                return UIInteractionOutcome.CreateSuccess(
                    OpSetValue,
                    targetDesc,
                    dropdownId,
                    resolvedPath,
                    string.Format(CultureInfo.InvariantCulture, "Set Dropdown '{0}' ({1}) option index to {2}.", go.name, resolvedPath, parsedIndex));
            }

            return UIInteractionOutcome.CreateFailure(
                OpSetValue,
                targetDesc,
                reportInstanceId,
                resolvedPath,
                string.Format("Operation 'set_value' requires a Toggle, Slider, or Dropdown component, but none is available on '{0}' ({1}).", go.name, resolvedPath));
        }

        private struct ResolvedTarget
        {
            public GameObject GameObject;
            public Component MatchedComponent;
            public string HierarchyPath;
        }

        private static ResolvedTarget ResolveTarget(int instanceId, string normalizedPath)
        {
            ResolvedTarget result = new ResolvedTarget();

            Transform[] allTransforms = UnityEngine.Object.FindObjectsOfType<Transform>(true);
            if (allTransforms == null)
            {
                return result;
            }

            for (int i = 0; i < allTransforms.Length; i++)
            {
                Transform t = allTransforms[i];
                if (t == null || t.gameObject == null)
                {
                    continue;
                }

                GameObject go = t.gameObject;
                string currentPath = BuildHierarchyPath(t);

                // If both instanceId and path are supplied, require path to match as well
                if (!string.IsNullOrEmpty(normalizedPath) && !string.Equals(currentPath, normalizedPath, StringComparison.Ordinal))
                {
                    continue;
                }

                if (instanceId != 0)
                {
                    // Check if instanceId matches a specific supported UI component on this GameObject
                    Component matchedComp = FindSupportedComponentByInstanceId(go, instanceId);
                    if (matchedComp != null)
                    {
                        result.GameObject = go;
                        result.MatchedComponent = matchedComp;
                        result.HierarchyPath = currentPath;
                        return result;
                    }

                    // Or if instanceId matches the GameObject's own gameObjectInstanceId
                    if (go.GetInstanceID() == instanceId)
                    {
                        result.GameObject = go;
                        result.MatchedComponent = null;
                        result.HierarchyPath = currentPath;
                        return result;
                    }
                }
                else if (!string.IsNullOrEmpty(normalizedPath))
                {
                    // Resolved by exact hierarchy path
                    result.GameObject = go;
                    result.MatchedComponent = null;
                    result.HierarchyPath = currentPath;
                    return result;
                }
            }

            return result;
        }

        private static Component FindSupportedComponentByInstanceId(GameObject go, int instanceId)
        {
            Button btn = go.GetComponent<Button>();
            if (btn != null && btn.GetInstanceID() == instanceId) return btn;

            InputField input = go.GetComponent<InputField>();
            if (input != null && input.GetInstanceID() == instanceId) return input;

            Component tmpInput = UnityUIDiscoveryProvider.FindTmpInputField(go);
            if (tmpInput != null && tmpInput.GetInstanceID() == instanceId) return tmpInput;

            Toggle toggle = go.GetComponent<Toggle>();
            if (toggle != null && toggle.GetInstanceID() == instanceId) return toggle;

            Slider slider = go.GetComponent<Slider>();
            if (slider != null && slider.GetInstanceID() == instanceId) return slider;

            Dropdown dropdown = go.GetComponent<Dropdown>();
            if (dropdown != null && dropdown.GetInstanceID() == instanceId) return dropdown;

            Text txt = go.GetComponent<Text>();
            if (txt != null && txt.GetInstanceID() == instanceId) return txt;

            return null;
        }

        private static string FormatTargetDescription(int instanceId, string path)
        {
            if (instanceId != 0 && !string.IsNullOrEmpty(path))
            {
                return string.Format("instanceId={0}, path='{1}'", instanceId, path);
            }
            if (instanceId != 0)
            {
                return string.Format("instanceId={0}", instanceId);
            }
            if (!string.IsNullOrEmpty(path))
            {
                return string.Format("path='{0}'", path);
            }
            return "unspecified";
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

