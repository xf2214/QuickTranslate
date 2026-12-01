using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Xunit;

namespace QuickTranslate.Tests.App;

public class AppDpiAwarenessTests
{
    [Fact]
    public void WindowsAppHost_DeclaresPerMonitorV2InItsEmbeddedManifest()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "QuickTranslate.App.exe");
        Assert.True(File.Exists(executable));

        const uint loadLibraryAsDataFile = 0x00000002;
        const uint loadLibraryAsImageResource = 0x00000020;
        nint module = LoadLibraryExW(executable, 0, loadLibraryAsDataFile | loadLibraryAsImageResource);
        Assert.NotEqual(0, module);
        try
        {
            const int processManifest = 1;
            const int manifestResourceType = 24;
            nint resource = FindResourceW(module, processManifest, manifestResourceType);
            Assert.NotEqual(0, resource);
            nint data = LockResource(LoadResource(module, resource));
            Assert.NotEqual(0, data);
            var bytes = new byte[SizeofResource(module, resource)];
            Marshal.Copy(data, bytes, 0, bytes.Length);

            var manifest = XDocument.Parse(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
            XNamespace settings = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";
            string? mode = manifest.Descendants(settings + "dpiAwareness").SingleOrDefault()?.Value;
            Assert.Equal("PerMonitorV2", mode?.Split(',')[0].Trim());
        }
        finally
        {
            _ = FreeLibrary(module);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LoadLibraryExW(string fileName, nint reserved, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint FindResourceW(nint module, nint name, nint type);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LoadResource(nint module, nint resource);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LockResource(nint resource);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SizeofResource(nint module, nint resource);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint module);
}
