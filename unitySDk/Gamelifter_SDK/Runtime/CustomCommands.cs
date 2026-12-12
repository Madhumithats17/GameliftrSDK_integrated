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
        /// Unregisters a previously registered custom game command.
        /// Returns true if the command was found and removed.
        /// </summary>
        bool UnregisterCommand(string commandName);

        /// <summary>
        /// Returns true if a custom command with the specified name is currently registered.
        /// </summary>
        bool IsCommandRegistered(string commandName);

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
        private static readonly HashSet<string> ReservedBuiltInCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "authenticate",
            "ping",
            "gameobject.find",
            "ui.find",
            "ui.interact",
            "logs.get"
        };

        private readonly Dictionary<string, CustomCommandHandler> _commands =
            new Dictionary<string, CustomCommandHandler>(StringComparer.OrdinalIgnoreCase);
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
            string normalized = ValidateAndNormalizeCommandName(commandName);
            if (handler == null)
            {
                throw new ArgumentNullException("handler", "Custom command handler cannot be null.");
            }

            lock (_lock)
            {
                if (_commands.ContainsKey(normalized))
                {
                    throw new InvalidOperationException(
                        string.Format("Custom command '{0}' is already registered.", normalized));
                }

                _commands[normalized] = handler;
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

        public CustomCommandResult ExecuteCommand(CustomCommandContext context)
        {
            if (context == null || string.IsNullOrWhiteSpace(context.command))
            {
                return CustomCommandResult.Failure("Custom command execution failed: command name is missing.");
            }

            string commandName = context.command.Trim();
            CustomCommandHandler handler;
            lock (_lock)
            {
                if (!_commands.TryGetValue(commandName, out handler))
                {
                    return CustomCommandResult.Failure(string.Format("Unknown action '{0}'.", commandName));
                }
            }

            CustomCommandResult outcome = handler(context);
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

