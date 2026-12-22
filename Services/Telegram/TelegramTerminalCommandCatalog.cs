using System;
using GitDeployPro.Models;

namespace GitDeployPro.Services.Telegram
{
    internal static class TelegramTerminalCommandCatalog
    {
        public const string GoBuildExcoreCommand =
            "cd /var/www/crypto.nitron.pro/core && CGO_ENABLED=0 go build -o bin/excore ./cmd/excore && sudo systemctl restart excore && sudo systemctl status excore --no-pager";

        public const string BuiltInMigrateId = "__builtin_php_artisan_migrate";
        public const string BuiltInMigrateCommand = "php artisan migrate --force";

        public static TelegramTerminalCommand CreateGoBuildExcore(string projectPath)
        {
            return new TelegramTerminalCommand
            {
                Description = "Go build",
                Command = GoBuildExcoreCommand,
                ProjectPath = projectPath,
                NotifyBeforeRun = true,
                NotifyMessage = string.Empty
            };
        }

        public static TelegramTerminalCommand CreateBuiltInMigrate()
        {
            return new TelegramTerminalCommand
            {
                Id = BuiltInMigrateId,
                Description = "php artisan migrate",
                Command = BuiltInMigrateCommand,
                ProjectPath = string.Empty,
                NotifyBeforeRun = false,
                NotifyMessage = string.Empty
            };
        }

        public static bool IsGlobalPreset(TelegramTerminalCommand? preset)
        {
            return preset != null
                   && (string.Equals(preset.Id, BuiltInMigrateId, StringComparison.OrdinalIgnoreCase)
                       || string.IsNullOrWhiteSpace(preset.ProjectPath));
        }
    }
}
