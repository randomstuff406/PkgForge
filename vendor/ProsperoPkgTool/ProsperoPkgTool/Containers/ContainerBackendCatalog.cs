namespace ProsperoPkgTool.Containers;

public static class ContainerBackendCatalog
{
    public static IReadOnlyList<ContainerBackendDescriptor> All { get; } =
    [
        new("ps5-pkg", "PS5 CNT/FIH fake/debug package", ContainerBackendStatus.Experimental,
            ContainerCapabilities.Inspect | ContainerCapabilities.List |
            ContainerCapabilities.Extract | ContainerCapabilities.Verify |
            ContainerCapabilities.Create),
        new("ffpkg", "FFPKG / UFS2 image", ContainerBackendStatus.Experimental,
            ContainerCapabilities.Inspect | ContainerCapabilities.List | ContainerCapabilities.Extract),
        new("ffpfsc", "FFPFSC compressed image", ContainerBackendStatus.Experimental,
            ContainerCapabilities.Inspect | ContainerCapabilities.List | ContainerCapabilities.Extract),
        new("exfat", "Raw exFAT image", ContainerBackendStatus.Experimental,
            ContainerCapabilities.Inspect | ContainerCapabilities.List | ContainerCapabilities.Extract),
        new("folder", "Unpacked application folder", ContainerBackendStatus.Experimental,
            ContainerCapabilities.Inspect | ContainerCapabilities.List | ContainerCapabilities.Extract),
    ];
}
