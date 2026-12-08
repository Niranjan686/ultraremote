using System.IO;
using UltraRemote.Core.Models;

namespace UltraRemote.Client.Services;

public static class RemoteFileManagerService
{
    public static FileManagerResultDto ExecuteLocal(FileManagerCommandDto cmd, SessionPermissions permissions)
    {
        if (!permissions.HasFlag(SessionPermissions.FileManage))
        {
            return new FileManagerResultDto(cmd.RequestId, false, cmd.Path, "Remote file management permission is disabled.");
        }

        try
        {
            switch (cmd.Action)
            {
                case "list":
                {
                    if (string.IsNullOrWhiteSpace(cmd.Path))
                    {
                        var drives = DriveInfo.GetDrives()
                            .Where(d => d.IsReady)
                            .Select(d => new FileEntryDto(d.Name, d.RootDirectory.FullName, true, d.TotalSize, DateTimeOffset.UtcNow))
                            .ToList();
                        return new FileManagerResultDto(cmd.RequestId, true, "", null, drives);
                    }

                    var dir = new DirectoryInfo(cmd.Path);
                    if (!dir.Exists)
                    {
                        return new FileManagerResultDto(cmd.RequestId, false, cmd.Path, "Directory does not exist.");
                    }

                    var entries = new List<FileEntryDto>();
                    foreach (var d in dir.EnumerateDirectories())
                    {
                        entries.Add(new FileEntryDto(d.Name, d.FullName, true, 0, d.LastWriteTimeUtc));
                    }
                    foreach (var f in dir.EnumerateFiles())
                    {
                        entries.Add(new FileEntryDto(f.Name, f.FullName, false, f.Length, f.LastWriteTimeUtc));
                    }
                    return new FileManagerResultDto(cmd.RequestId, true, dir.FullName, null, entries);
                }

                case "mkdir":
                {
                    if (string.IsNullOrWhiteSpace(cmd.NewPathOrName))
                    {
                        return new FileManagerResultDto(cmd.RequestId, false, cmd.Path, "Folder name is required.");
                    }
                    var target = Path.Combine(cmd.Path, Path.GetFileName(cmd.NewPathOrName));
                    Directory.CreateDirectory(target);
                    return new FileManagerResultDto(cmd.RequestId, true, cmd.Path, null);
                }

                case "rename":
                {
                    if (string.IsNullOrWhiteSpace(cmd.NewPathOrName))
                    {
                        return new FileManagerResultDto(cmd.RequestId, false, cmd.Path, "New name is required.");
                    }
                    string parent = Path.GetDirectoryName(cmd.Path) ?? "";
                    string dest = Path.Combine(parent, Path.GetFileName(cmd.NewPathOrName));
                    if (Directory.Exists(cmd.Path))
                    {
                        Directory.Move(cmd.Path, dest);
                    }
                    else if (File.Exists(cmd.Path))
                    {
                        File.Move(cmd.Path, dest);
                    }
                    return new FileManagerResultDto(cmd.RequestId, true, parent, null);
                }

                case "delete":
                {
                    if (Directory.Exists(cmd.Path))
                    {
                        Directory.Delete(cmd.Path, recursive: true);
                    }
                    else if (File.Exists(cmd.Path))
                    {
                        File.Delete(cmd.Path);
                    }
                    return new FileManagerResultDto(cmd.RequestId, true, Path.GetDirectoryName(cmd.Path), null);
                }

                default:
                    return new FileManagerResultDto(cmd.RequestId, false, cmd.Path, $"Unknown action: {cmd.Action}");
            }
        }
        catch (Exception ex)
        {
            return new FileManagerResultDto(cmd.RequestId, false, cmd.Path, ex.Message);
        }
    }
}
