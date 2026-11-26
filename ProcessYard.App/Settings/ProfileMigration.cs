using ProcessYard.Core;

namespace ProcessYard.App.Settings;

internal static class ProfileMigration
{
    internal static void MoveSettings(string legacyDirectory, string directory)
    {
        MoveIfMissing(DesktopPreferences.FileName);
        MoveIfMissing(ProfileFileNames.ManagerSettings);

        void MoveIfMissing(string fileName)
        {
            var source = Path.Combine(legacyDirectory, fileName);
            var destination = Path.Combine(directory, fileName);
            if (File.Exists(source) && !File.Exists(destination) && !Directory.Exists(destination))
            {
                Directory.CreateDirectory(directory);
                File.Move(source, destination);
            }
        }
    }

    internal static void RemoveEmptyDirectory(string directory)
    {
        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory);
        }
    }
}
