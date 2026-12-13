function New-PortableShortcut {
    param([Parameter(Mandatory = $true)][string]$PackageRoot)

    $package = [System.IO.Path]::GetFullPath($PackageRoot)
    $appFolder = Join-Path $package 'app'
    $target = Join-Path $appFolder 'PlayableShowcase.exe'
    $shortcutPath = Join-Path $package 'Start Playable Showcase.lnk'
    if (-not (Test-Path -LiteralPath $target -PathType Leaf)) {
        throw "Cannot create the portable shortcut because the app is missing: $target"
    }

    $source = @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Runtime.InteropServices.ComTypes;

[ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPortableShellLink
{
    void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, IntPtr findData, uint flags);
    void GetIDList(out IntPtr itemIdList);
    void SetIDList(IntPtr itemIdList);
    void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int size);
    void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
    void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int size);
    void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
    void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int size);
    void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
    void GetHotkey(out short hotkey);
    void SetHotkey(short hotkey);
    void GetShowCmd(out int showCommand);
    void SetShowCmd(int showCommand);
    void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int size, out int iconIndex);
    void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
    void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relativeTargetPath, uint reserved);
    void Resolve(IntPtr window, uint flags);
    void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
}

[ComImport, Guid("00021401-0000-0000-C000-000000000046"), ClassInterface(ClassInterfaceType.None)]
class PortableShellLinkClass { }

public static class PortableShortcutWriter
{
    public static void Create(string shortcutPath, string targetPath, string workingDirectory, string description)
    {
        var link = (IPortableShellLink)new PortableShellLinkClass();
        try
        {
            link.SetPath(targetPath);
            link.SetWorkingDirectory(workingDirectory);
            link.SetDescription(description);
            link.SetRelativePath(@".\app\PlayableShowcase.exe", 0);
            ((IPersistFile)link).Save(shortcutPath, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
        }
    }

    public static string ResolveTarget(string shortcutPath)
    {
        var link = (IPortableShellLink)new PortableShellLinkClass();
        try
        {
            ((IPersistFile)link).Load(shortcutPath, 0);
            link.Resolve(IntPtr.Zero, 1);
            var target = new StringBuilder(32768);
            link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
            return target.ToString();
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
        }
    }
}
'@

    if (-not ('PortableShortcutWriter' -as [type])) {
        Add-Type -TypeDefinition $source -Language CSharp -ErrorAction Stop
    }
    [PortableShortcutWriter]::Create($shortcutPath, $target, $appFolder, 'Start Playable Showcase')
}
