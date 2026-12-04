param(
    [Parameter(Mandatory)][string]$Setup,
    [Parameter(Mandatory)][string]$Guard,
    [Parameter(Mandatory)][string]$PackageId,
    [Parameter(Mandatory)][string]$Output
)

$ErrorActionPreference = 'Stop'
if (-not ('ImageReducerSetupResources' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class ImageReducerSetupResources
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr BeginUpdateResourceW(string path, bool deleteExistingResources);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool UpdateResourceW(IntPtr handle, IntPtr kind, IntPtr id, ushort language, byte[] bytes, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool EndUpdateResourceW(IntPtr handle, bool discard);

    public static void Embed(string path, byte[] setup, byte[] packageId)
    {
        var handle = BeginUpdateResourceW(path, false);
        if (handle == IntPtr.Zero) throw new Win32Exception();
        bool commit = false;
        try
        {
            Put(handle, 101, setup);
            Put(handle, 102, packageId);
            commit = true;
        }
        finally
        {
            if (!EndUpdateResourceW(handle, !commit) && commit) throw new Win32Exception();
        }
    }

    private static void Put(IntPtr handle, int id, byte[] bytes)
    {
        const int rawData = 10;
        if (!UpdateResourceW(handle, (IntPtr)rawData, (IntPtr)id, 0, bytes, (uint)bytes.Length))
            throw new Win32Exception();
    }
}
'@
}

Copy-Item -LiteralPath $Guard -Destination $Output
[ImageReducerSetupResources]::Embed($Output, [IO.File]::ReadAllBytes($Setup), [Text.Encoding]::Unicode.GetBytes($PackageId))
