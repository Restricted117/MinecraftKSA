using System.Runtime.InteropServices;
using Brutal;
using Brutal.ImGuiApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using KSA;

namespace MinecraftKSA;

/// Which surface shows the game. Exactly one at a time.
internal enum McDisplayMode { Window, World }

internal static class McDebug
{
    public static bool Texture = false;
    public static McDisplayMode Display = McDisplayMode.Window;
}

internal interface IMcTexture : IDisposable
{
    bool Valid { get; }
    bool Ready { get; }
    ImTextureRef Ref { get; }
    string Diag { get; }
    VkImageView View { get; }
    int Width { get; }
    int Height { get; }
    void Upload(byte[] rgba, int w, int h);
}

internal sealed unsafe class McTexture : IMcTexture
{
    private static readonly VkAllocator NoAllocator = null!;
    private const int StagingBytes = McGameThread.MaxWidth * McGameThread.MaxHeight * 4;

    private VkImage _image;
    private VkDeviceMemory _memory;
    private VkImageView _view;
    private ImTextureRef _ref;
    private StagingPool? _pool;
    private int _w, _h, _recreates;
    private long _uploads;
    private long _lastRecreateMs;
    private bool _registered;

    public static string LastInfo = "(no texture created yet)";

    public bool Valid => _registered;
    public bool Ready => _registered;
    public ImTextureRef Ref => _ref;
    public string Diag => _registered ? $"{_w}x{_h} vk" : "no texture";
    public VkImageView View => _view;
    public int Width => _w;
    public int Height => _h;

    private static void Log(string m)
    {
        Console.WriteLine($"[MinecraftKSA] {m}");
        McLog.Line(m);
    }

    public void Upload(byte[] rgba, int w, int h)
    {
        if (w < 1 || h < 1 || rgba.Length < w * h * 4) return;
        if (w * h * 4 > StagingBytes) return;

        if (!_registered || w != _w || h != _h)
        {
            long now = Environment.TickCount64;
            if (now - _lastRecreateMs < 250) return;
            _lastRecreateMs = now;
            _recreates++;
            Log($"Create #{_recreates} {w}x{h}");
            ReleaseImage();
            Create(w, h);
        }

        // Create() does NOT register — that happens after the first Copy.
        if (_image.IsNull() || _w != w || _h != h) return;

        Copy(rgba, w, h);

        if (!_registered)
        {
            _ref = ImGuiBackend.Vulkan.AddTexture(
                Program.PointClampedSampler, _view, VkImageLayout.ShaderReadOnlyOptimal);
            _registered = true;
            Log($"AddTexture ok ({w}x{h})");
        }
    }

    private static int FindMemoryType(VkMemoryPropertyFlags required, uint typeBits)
    {
        var props = Program.GetRenderer().Device.PhysicalDevice.GetMemoryProperties();
        var types = MemoryMarshal.CreateSpan(ref props.MemoryTypes[0], (int)props.MemoryTypeCount);
        for (int i = 0; i < types.Length; i++)
            if ((types[i].PropertyFlags & required) == required && (typeBits & (1u << i)) != 0)
                return i;
        return -1;
    }

    private void Create(int w, int h)
    {
        var device = Program.GetRenderer().Device;

        var ci = new VkImageCreateInfo
        {
            ImageType = VkImageType._2D,
            Format = VkFormat.R8G8B8A8UNorm,
            Extent = new VkExtent3D { Width = w, Height = h, Depth = 1 },
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = VkSampleCountFlags._1Bit,
            Tiling = VkImageTiling.Optimal,
            Usage = VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit,
            SharingMode = VkSharingMode.Exclusive,
            InitialLayout = VkImageLayout.Undefined,
        };
        _image = device.CreateImage(in ci, NoAllocator);
        device.SetDebugName<VkImage>(_image, "MinecraftKSA Color Image");

        var req = device.GetImageMemoryRequirements(_image);
        int typeIndex = FindMemoryType(VkMemoryPropertyFlags.DeviceLocalBit, (uint)req.MemoryTypeBits);
        if (typeIndex < 0)
            throw new Exception($"[MinecraftKSA] no device-local memory type for bits 0x{(uint)req.MemoryTypeBits:X}");

        Log($"alloc image size={req.Size} typeIndex={typeIndex} bits=0x{(uint)req.MemoryTypeBits:X}");
        var ai = new VkMemoryAllocateInfo
        {
            AllocationSize = (ByteSize64)req.Size,
            MemoryTypeIndex = typeIndex,
        };
        _memory = device.AllocateMemory(in ai, NoAllocator);
        device.SetDebugName<VkDeviceMemory>(_memory, "MinecraftKSA Color Memory");
        device.BindImageMemory(_image, _memory, (ByteSize64)ByteSize.Zero);

        var vi = new VkImageViewCreateInfo
        {
            Image = _image,
            ViewType = VkImageViewType._2D,
            Format = VkFormat.R8G8B8A8UNorm,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                LevelCount = 1,
                LayerCount = 1,
            },
        };
        _view = device.CreateImageView(in vi, NoAllocator);
        device.SetDebugName<VkImageView>(_view, "MinecraftKSA Color View");

        _w = w; _h = h;
        LastInfo = $"{w}x{h} imageMem={req.Size} typeIndex={typeIndex}";
    }

    private void Copy(byte[] rgba, int w, int h)
    {
        var renderer = Program.GetRenderer();
        _pool ??= renderer.Allocator.CreateStagingPool(renderer.Graphics, 1);

        int bytes = w * h * 4;
        BufferEx staging = _pool.AddStagingBuffer(ByteSize.Of(StagingBytes));
        using (var mapped = staging.Map<BufferEx>())
            rgba.AsSpan(0, bytes).CopyTo(mapped.AsSpan<byte>());

        var cmd = _pool.NextCommandBuffer();
        cmd.Begin<CommandBuffer>(new VkCommandBufferBeginInfo
        {
            Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit,
        });

        var sub = new VkImageSubresourceRange
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            LevelCount = 1,
            LayerCount = 1,
        };

        var toDst = new VkImageMemoryBarrier
        {
            DstAccessMask = VkAccessFlags.TransferWriteBit,
            OldLayout = _uploads == 0 ? VkImageLayout.Undefined : VkImageLayout.ShaderReadOnlyOptimal,
            NewLayout = VkImageLayout.TransferDstOptimal,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Image = _image,
            SubresourceRange = sub,
        };
        var bufBar = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.HostWriteBit,
            DstAccessMask = VkAccessFlags.TransferReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = staging.VkBuffer,
            Offset = (ByteSize64)ByteSize.Zero,
            Size = (ByteSize64)ByteSize.Of(bytes),
        };

        cmd.PipelineBarrier<CommandBuffer>(
            VkPipelineStageFlags.HostBit | VkPipelineStageFlags.FragmentShaderBit,
            VkPipelineStageFlags.TransferBit, VkDependencyFlags.None,
            ReadOnlySpan<VkMemoryBarrier>.Empty,
            MemoryMarshal.CreateReadOnlySpan(ref bufBar, 1),
            MemoryMarshal.CreateReadOnlySpan(ref toDst, 1));

        var region = new VkBufferImageCopy
        {
            ImageSubresource = new VkImageSubresourceLayers
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                LayerCount = 1,
            },
            ImageExtent = new VkExtent3D { Width = w, Height = h, Depth = 1 },
            ImageOffset = new VkOffset3D { X = 0, Y = 0, Z = 0 },
        };
        cmd.CopyBufferToImage<CommandBuffer>(
            staging.VkBuffer, _image, VkImageLayout.TransferDstOptimal,
            MemoryMarshal.CreateReadOnlySpan(ref region, 1));

        var toRead = toDst with
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit,
            OldLayout = VkImageLayout.TransferDstOptimal,
            NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };
        cmd.PipelineBarrier<CommandBuffer>(
            VkPipelineStageFlags.TransferBit, VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            ReadOnlySpan<VkMemoryBarrier>.Empty,
            ReadOnlySpan<VkBufferMemoryBarrier>.Empty,
            MemoryMarshal.CreateReadOnlySpan(ref toRead, 1));

        cmd.End<CommandBuffer>();
        _pool.Submit();
        _pool.Wait();
        _uploads++;
    }

    private void ReleaseImage()
    {
        var device = Program.GetRenderer().Device;
        if (_registered)
        {
            device.WaitIdle();
            ImGuiBackend.Vulkan.RemoveTexture(_ref);
            _registered = false;
            _ref = default;
        }
        if (!_view.IsNull()) { device.DestroyImageView(_view, NoAllocator); _view = default; }
        if (!_image.IsNull()) { device.DestroyImage(_image, NoAllocator); _image = default; }
        if (!_memory.IsNull()) { device.FreeMemory(_memory, NoAllocator); _memory = default; }
        _w = _h = 0; _uploads = 0;
    }

    public void Dispose()
    {
        ReleaseImage();
        _pool?.Dispose();
        _pool = null;
    }
}