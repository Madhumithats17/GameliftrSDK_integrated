using System;
using System.Collections.Generic;
using UnityEngine;

namespace GameLifter.SDK
{
    /// <summary>
    /// Represents a validated custom command invocation request passed to a game-registered handler.
    /// Executes on the Unity main thread so handlers can safely access Unity APIs.
    /// </summary>
    [Serializable]
    public class CustomCommandContext
    {
        public string id;
        public string command;
        public string parameters;
    }

    /// <summary>
    /// Represents the structured outcome returned by a game-registered custom command handler.
    /// Ensures only JSON-safe string/message/result data is returned—never raw UnityEngine.Object instances.
    /// </summary>
    [Serializable]
    public class CustomCommandResult
    {
        public bool success;
        public string message;
        public string result;
        public string error;

        public static CustomCommandResult Success(string resultData = "", string message = "Custom command executed successfully.")
        {
            return new CustomCommandResult
            {
                success = true,
                message = message ?? string.Empty,
                result = resultData ?? string.Empty,
                error = string.Empty
            };
        }

        public static CustomCommandResult Failure(string errorMessage)
        {
            return new CustomCommandResult
            {
                success = false,
                message = string.Empty,
                result = string.Empty,
                error = string.IsNullOrWhiteSpace(errorMessage) ? "Custom command failed." : errorMessage.Trim()
            };
        }
    }

    /// <summary>
    /// Protocol 1.0 metadata descriptor for a registered custom command (<c>commands.describe</c>).
    /// </summary>
    [Serializable]
    public class CustomCommandDescriptor
    {
        public string name;
        public string description;
        public bool readOnly;
        public string argumentsSchemaJson;
        public string resultSchemaJson;
    }

    /// <summary>
    /// Delegate signature for game-registered custom command handlers.
    /// </summary>
    public delegate CustomCommandResult CustomCommandHandler(CustomCommandContext context);

    /// <summary>
    /// Provider interface that separates custom game command registration and execution
    /// from built-in SDK command routing and WebSocket communication.
    /// </summary>
    public interface ICustomCommandRegistry
    {
        /// <summary>
        /// Registers a custom game command handler.
        /// Throws ArgumentException for invalid/reserved names or InvalidOperationException if already registered.
        /// </summary>
        void RegisterCommand(string commandName, CustomCommandHandler handler);

        /// <summary>
        /// Registers a custom game command handler with Protocol 1.0 descriptor metadata.
        /// </summary>
        void RegisterCommand(
            string commandName,
            CustomCommandHandler handler,
            string description,
            bool readOnly = false,
            string argumentsSchemaJson = "{}",
            string resultSchemaJson = "{}");

        /// <summary>
        /// Unregisters a previously registered custom game command.
        /// Returns true if the command was found and removed.
        /// </summary>
        bool UnregisterCommand(string commandName);

        /// <summary>
        /// Returns true if a custom command with the specified name is currently registered.
        /// </summary>
        bool IsCommandRegistered(string commandName);

        /// <summary>
        /// Returns all currently registered custom command names.
        /// </summary>
        string[] ListCommands();

        /// <summary>
        /// Returns Protocol 1.0 descriptor metadata for all registered custom commands.
        /// </summary>
        CustomCommandDescriptor[] DescribeCommands();

        /// <summary>
        /// Executes a registered custom command on the Unity main thread and returns a validated result.
        /// </summary>
        CustomCommandResult ExecuteCommand(CustomCommandContext context);
    }

    /// <summary>
    /// Default implementation of <see cref="ICustomCommandRegistry"/>.
    /// Keeps custom game commands strictly isolated from built-in SDK commands, rejects duplicate
    /// or reserved command registrations, and validates handler inputs/outputs.
    /// </summary>
    public class CustomCommandRegistry : ICustomCommandRegistry
    {
        public const int MaxCommandNameLength = 128;
        public const int MaxDescriptionLength = 512;
        public const int MaxArgumentsSchemaLength = 4096;
        public const int MaxResultSchemaLength = 16384;

        private sealed class RegisteredCommandEntry
        {
            public CustomCommandHandler Handler;
            public CustomCommandDescriptor Descriptor;
        }

        private static readonly HashSet<string> ReservedBuiltInCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "authenticate",
            "ping",
            "hierarchy.children",
            "gameobject.find",
            "ui.find",
            "ui.get",
            "ui.click",
            "ui.setText",
            "ui.setValue",
            "ui.invoke",
            "ui.interact",
            "logs.get",
            "logs.subscribe",
            "logs.unsubscribe",
            "commands.list",
            "commands.describe",
            "commands.execute"
        };

        private readonly Dictionary<string, RegisteredCommandEntry> _commands =
            new Dictionary<string, RegisteredCommandEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new object();

        /// <summary>
        /// Validates that a custom command name is non-empty, contains only safe characters
        /// (letters, digits, '.', '_', '-'), and does not conflict with reserved built-in SDK commands.
        /// </summary>
        public static string ValidateAndNormalizeCommandName(string commandName)
        {
            if (string.IsNullOrWhiteSpace(commandName))
            {
                throw new ArgumentException("Custom command name cannot be null, empty, or whitespace.", "commandName");
            }

            string trimmed = commandName.Trim();
            if (trimmed.Length > MaxCommandNameLength)
            {
                throw new ArgumentException(
                    string.Format("Custom command name exceeds {0} characters.", MaxCommandNameLength),
                    "commandName");
            }

            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                bool isValidChar = char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-';
                if (!isValidChar)
                {
                    throw new ArgumentException(
                        string.Format("Invalid custom command name '{0}'. Only letters, digits, '.', '_', and '-' are allowed.", trimmed),
                        "commandName");
                }
            }

            if (ReservedBuiltInCommands.Contains(trimmed))
            {
                throw new ArgumentException(
                    string.Format("Cannot register custom command '{0}' because it is a reserved built-in SDK command.", trimmed),
                    "commandName");
            }

            return trimmed;
        }

        public void RegisterCommand(string commandName, CustomCommandHandler handler)
        {
            RegisterCommand(commandName, handler, string.Empty, false, "{}", "{}");
        }

        public void RegisterCommand(
            string commandName,
            CustomCommandHandler handler,
            string description,
            bool readOnly = false,
            string argumentsSchemaJson = "{}",
            string resultSchemaJson = "{}")
        {
            string normalized = ValidateAndNormalizeCommandName(commandName);
            if (handler == null)
            {
                throw new ArgumentNullException("handler", "Custom command handler cannot be null.");
            }

            string normalizedDesc = description ?? string.Empty;
            if (normalizedDesc.Length > MaxDescriptionLength)
            {
                throw new ArgumentException(
                    string.Format("Command description exceeds {0} characters.", MaxDescriptionLength),
                    "description");
            }

            string normalizedArgsSchema = string.IsNullOrWhiteSpace(argumentsSchemaJson) ? "{}" : argumentsSchemaJson.Trim();
            if (normalizedArgsSchema.Length > MaxArgumentsSchemaLength)
            {
                throw new ArgumentException(
                    string.Format("argumentsSchemaJson exceeds {0} characters.", MaxArgumentsSchemaLength),
                    "argumentsSchemaJson");
            }

            string normalizedResSchema = string.IsNullOrWhiteSpace(resultSchemaJson) ? "{}" : resultSchemaJson.Trim();
            if (normalizedResSchema.Length > MaxResultSchemaLength)
            {
                throw new ArgumentException(
                    string.Format("resultSchemaJson exceeds {0} characters.", MaxResultSchemaLength),
                    "resultSchemaJson");
            }

            var entry = new RegisteredCommandEntry
            {
                Handler = handler,
                Descriptor = new CustomCommandDescriptor
                {
                    name = normalized,
                    description = normalizedDesc,
                    readOnly = readOnly,
                    argumentsSchemaJson = normalizedArgsSchema,
                    resultSchemaJson = normalizedResSchema
                }
            };

            lock (_lock)
            {
                if (_commands.ContainsKey(normalized))
                {
                    throw new InvalidOperationException(
                        string.Format("Custom command '{0}' is already registered.", normalized));
                }

                _commands[normalized] = entry;
            }
        }

        public bool UnregisterCommand(string commandName)
        {
            if (string.IsNullOrWhiteSpace(commandName))
            {
                return false;
            }

            lock (_lock)
            {
                return _commands.Remove(commandName.Trim());
            }
        }

        public bool IsCommandRegistered(string commandName)
        {
            if (string.IsNullOrWhiteSpace(commandName))
            {
                return false;
            }

            lock (_lock)
            {
                return _commands.ContainsKey(commandName.Trim());
            }
        }

        public string[] ListCommands()
        {
            lock (_lock)
            {
                var names = new string[_commands.Count];
                _commands.Keys.CopyTo(names, 0);
                Array.Sort(names, StringComparer.Ordinal);
                return names;
            }
        }

        public CustomCommandDescriptor[] DescribeCommands()
        {
            lock (_lock)
            {
                var list = new List<CustomCommandDescriptor>(_commands.Count);
                foreach (RegisteredCommandEntry entry in _commands.Values)
                {
                    if (entry != null && entry.Descriptor != null)
                    {
                        list.Add(new CustomCommandDescriptor
                        {
                            name = entry.Descriptor.name,
                            description = entry.Descriptor.description,
                            readOnly = entry.Descriptor.readOnly,
                            argumentsSchemaJson = entry.Descriptor.argumentsSchemaJson,
                            resultSchemaJson = entry.Descriptor.resultSchemaJson
                        });
                    }
                }
                list.Sort((a, b) => string.Compare(a.name, b.name, StringComparison.Ordinal));
                return list.ToArray();
            }
        }

        public CustomCommandResult ExecuteCommand(CustomCommandContext context)
        {
            if (context == null || string.IsNullOrWhiteSpace(context.command))
            {
                return CustomCommandResult.Failure("Custom command execution failed: command name is missing.");
            }

            string commandName = context.command.Trim();
            RegisteredCommandEntry entry;
            lock (_lock)
            {
                if (!_commands.TryGetValue(commandName, out entry) || entry == null || entry.Handler == null)
                {
                    return CustomCommandResult.Failure(string.Format("Unknown action '{0}'.", commandName));
                }
            }

            CustomCommandResult outcome = entry.Handler(context);
            if (outcome == null)
            {
                return CustomCommandResult.Failure(
                    string.Format("Custom command '{0}' returned a null or unsupported result.", commandName));
            }

            if (!outcome.success && string.IsNullOrWhiteSpace(outcome.error))
            {
                outcome.error = string.Format("Custom command '{0}' reported failure.", commandName);
            }

            return outcome;
        }
    }
}

