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
    public static bool Texture = false;   // off until Play is pressed
    public static McDisplayMode Display = McDisplayMode.World;

    /// Set at the very start of mod unload. By then GLFW may be terminated and
    /// the renderer disposing — touching either is a native crash, not a
    /// catchable exception. Everything teardown-related checks this.
    public static bool ShuttingDown = false;
}

internal interface IMcTexture : IDisposable
{
    bool Valid { get; }
    bool Ready { get; }
    ImTextureRef Ref { get; }
    string Diag { get; }

    /// The live view, for the world-space panels. Null until the first Create.
    VkImageView View { get; }
    int Width { get; }
    int Height { get; }

    void Upload(byte[] rgba, int w, int h);
}

/// Owns a VkImage in KSA's device, uploads through KSA's StagingPool, and
/// registers the view with ImGui via AddTexture. Bypasses ImTextureData and
/// ImGuiBackendVulkanImpl.UpdateTexture entirely.
internal sealed unsafe class McTexture : IMcTexture
{
    private static readonly VkAllocator NoAllocator = null!;

    // One staging size for every resolution. StagingPool keys its free-buffer
    // stacks by ByteSize, so a per-resolution size would leave a dead bucket
    // (and its host-visible memory) cached for each resolution ever applied.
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

    /// Interface entry point: bottom-up, as glReadPixels delivers it.
    public void Upload(byte[] rgba, int w, int h) => Upload(rgba, w, h, false);

    /// flipRows writes the source rows in reverse order, producing a top-down
    /// image. Needed for surfaces whose UVs follow the glTF/stb convention
    /// (v = 0 at the image top) — i.e. the monitor part's own screen mesh.
    public void Upload(byte[] rgba, int w, int h, bool flipRows)
    {
        if (McDebug.ShuttingDown) return;
        if (w < 1 || h < 1 || rgba.Length < w * h * 4) return;
        if (w * h * 4 > StagingBytes) return;   // larger than the fixed staging buffer

        if (!_registered || w != _w || h != _h)
        {
            // Rate limit, not a lifetime cap: many resolutions over a session
            // are fine, several per second are not.
            long now = Environment.TickCount64;
            if (now - _lastRecreateMs < 250) return;   // silent; retried next frame
            _lastRecreateMs = now;
            _recreates++;
            Log($"Create #{_recreates} {w}x{h}{(flipRows ? " flipped" : "")}");
            ReleaseImage();          // keeps _pool alive across the resize
            Create(w, h);
        }

        // Create() builds the image but does NOT register it — registration
        // happens after the first Copy below. Test the image, not _registered.
        if (_image.IsNull() || _w != w || _h != h)
        {
            Log($"upload skipped: image={(_image.IsNull() ? "null" : "ok")} tex={_w}x{_h} src={w}x{h}");
            return;
        }

        Copy(rgba, w, h, flipRows);

        if (!_registered)
        {
            // The image is now in ShaderReadOnlyOptimal, so the descriptor is safe.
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
        {
            if ((types[i].PropertyFlags & required) == required && (typeBits & (1u << i)) != 0)
                return i;
        }
        return -1;
    }

    private void Create(int w, int h)
    {
        var device = Program.GetRenderer().Device;

        // UNorm, never SRGB: UnlitMesh.frag applies gammaToLinear() itself, and
        // an SRGB source would double-decode and render visibly dark.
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

    private void Copy(byte[] rgba, int w, int h, bool flipRows)
    {
        var renderer = Program.GetRenderer();
        _pool ??= renderer.Allocator.CreateStagingPool(renderer.Graphics, 1);

        int bytes = w * h * 4;

        // Always request the same ByteSize, then copy only the used prefix.
        BufferEx staging = _pool.AddStagingBuffer(ByteSize.Of(StagingBytes));
        using (var mapped = staging.Map<BufferEx>())
        {
            var dst = mapped.AsSpan<byte>();
            var src = rgba.AsSpan(0, bytes);
            if (flipRows)
            {
                int stride = w * 4;
                for (int y = 0; y < h; y++)
                    src.Slice((h - 1 - y) * stride, stride).CopyTo(dst.Slice(y * stride, stride));
            }
            else src.CopyTo(dst);
        }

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

        // BufferRowLength / BufferImageHeight left at 0 => tightly packed w*h,
        // read from offset 0. The unused tail of the staging buffer is ignored.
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

    /// Tears down the GPU image but keeps the staging pool, so a resolution
    /// change doesn't churn command pools, fences and host-visible buffers.
    private void ReleaseImage()
    {
        if (McDebug.ShuttingDown)
        {
            _registered = false;
            _ref = default;
            _view = default; _image = default; _memory = default;
            _w = _h = 0; _uploads = 0;
            return;
        }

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
        if (!McDebug.ShuttingDown) _pool?.Dispose();
        _pool = null;
    }
}