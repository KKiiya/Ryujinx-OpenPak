namespace Ryujinx.Graphics.Vulkan
{
    static class Constants
    {
        public const int MaxVertexAttributes = 32;
        public const int MaxVertexBuffers = 32;
        public const int MaxTransformFeedbackBuffers = 4;
        public const int MaxRenderTargets = 8;
        public const int MaxViewports = 16;
        public const int MaxShaderStages = 5;
        public const int MaxUniformBuffersPerStage = 18;
        public const int MaxStorageBuffersPerStage = 16;
        public const int MaxTexturesPerStage = 64;
        public const int MaxImagesPerStage = 16;
        // (vertex-in-compute). Storage buffers: 4 (emulated transform feedback) and 3
        // constant buffer 17 of some Super Smash Bros. Ultimate shaders = binding 1 + 4 * 18 + 17 = 90
        // = 2 + 4 * 18 + 17 = 91.
        public const int ReservedUniformBufferBindings = 2;
        public const int ReservedStorageBufferBindings = 4 + 3;
        public const int ReservedTextureBindings = 2 + 32;
        public const int MaxUniformBufferBindings = MaxUniformBuffersPerStage * MaxShaderStages + ReservedUniformBufferBindings;
        public const int MaxStorageBufferBindings = MaxStorageBuffersPerStage * MaxShaderStages + ReservedStorageBufferBindings;
        public const int MaxTextureBindings = MaxTexturesPerStage * MaxShaderStages;
        public const int MaxImageBindings = MaxImagesPerStage * MaxShaderStages;
        public const int MaxPushDescriptorBinding = 64;

        public const ulong SparseBufferAlignment = 0x10000;
    }
}
