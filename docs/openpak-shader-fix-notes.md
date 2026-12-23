# OpenPak shader/pipeline regression notes

This document records the graphics changes that caused shader corruption and
`VK_ERROR_DEVICE_LOST` crashes after the slow-motion work, how they were fixed,
and which slow-motion changes must not be removed.

The regression was introduced in local commit
`49fcdfdf4b576371579c3f1293a88ef467a8eeaa`. The fix restores the clean
behavior from baseline commit
`d092c0eca5f77aa295067ea49b14fe5858bdf91e` for the affected pipeline, shader,
and buffer paths, while keeping the texture-copy batching/skipping fix intact.
Line numbers below refer to the version at `49fcdfdf4b576371579c3f1293a88ef467a8eeaa`.

## Shader and pipeline state issues

| File and lines | What caused the issue | How it was fixed |
| --- | --- | --- |
| `src/Ryujinx.Graphics.Vulkan/PipelineBase.cs:1927-1962` | The `_hasCurrentPipeline` shortcut returned early when the current program and `PipelineUid` matched, without checking `SpecializationData`, shader stages, pipeline layout, or render-pass compatibility. It could reuse/bind the wrong pipeline state. | Removed the shortcut by restoring the baseline pipeline creation path. |
| `src/Ryujinx.Graphics.Vulkan/PipelineBase.cs:1019-1021` | `SetProgram` returned immediately for the same program object, skipping layout/stage setup, descriptor-program updates, binding-barrier flags, and compute render-pass handling. | Restored baseline `SetProgram` behavior. |
| `src/Ryujinx.Graphics.Vulkan/PipelineBase.cs:824-835` | `SetDepthBias` compared against `_newState.DepthBias*`, which was never written by this method. Returning to zero bias after a non-zero bias could return early and leave the old dynamic depth-bias state active. | Restored unconditional `DynamicState.SetDepthBias(...)` and `SignalStateChange()`; restored `PipelineDynamicState.cs` baseline behavior as well. |
| `src/Ryujinx.Graphics.Vulkan/PipelineDynamicState.cs:48-129` | Early-return checks in blend constants, depth bias, scissor, stencil, and viewport setters could leave command-buffer dynamic state stale in combination with the pipeline state changes above. | Reverted the file to baseline behavior. |
| `src/Ryujinx.Graphics.Vulkan/PipelineBase.cs:703-724` | `Rebind` only set `_needsIndexBufferRebind`/`_vertexBuffersDirty` and did not commit the vertex-buffer updater, allowing stale index/vertex bindings after buffer data or mirror changes. | Restored immediate index/vertex rebind and `_vertexBufferUpdater.Commit(Cbs)`. |
| `src/Ryujinx.Graphics.Vulkan/PipelineBase.cs:1446-1447` | The Nvidia exception to the stride check enabled cached resolved vertex-buffer state for unaligned strides, and the surrounding cached vertex-buffer path could retain stale bindings. | Restored the baseline `VertexBufferAlignment`/stride cache condition and baseline `SetVertexBuffers`/`SetVertexAttribs` updates. |
| `src/Ryujinx.Graphics.Vulkan/PipelineBase.cs:82,1487-1501` | Added `_activeVertexBuffersMask` and state-change short-circuits changed when vertex bindings and pipeline state were re-signalled. | Reverted to baseline state handling. |

## Persistent Vulkan pipeline cache

| File and lines | What caused the issue | How it was fixed |
| --- | --- | --- |
| `src/Ryujinx.Graphics.Vulkan/VulkanPipelineCache.cs:13-188,195-278` | Added a persistent, disk-backed `VulkanPipelineCache` per title, loaded/saved at `:227` (`cache/shader/pipeline.cache`) and shared across programs with new locking. Stale/corrupt or cross-process pipeline cache data could feed broken pipelines into Vulkan. | Deleted `VulkanPipelineCache.cs` and restored per-renderer pipeline caches created/destroyed by `PipelineBase`. |
| `src/Ryujinx.Graphics.Vulkan/PipelineState.cs:338,387,412,686,704` | Pipeline creation was wrapped in new program/cache locks and used the persistent cache handle; failure logging was added on top of the new path. | Restored baseline `PipelineState` signatures and per-renderer `PipelineCache` usage. |
| `src/Ryujinx.Graphics.Vulkan/ShaderCollection.cs:57,69,79,84,163,654-689` | Programs shared the persistent pipeline cache and added a second lock around pipeline table access. | Restored baseline `ShaderCollection` constructor, cache tagging, and pipeline cache usage. |
| `src/Ryujinx.Graphics.Gpu/Shader/ShaderCache.cs:84,108-115,191,261,512,592,919-921` | Added `_cacheId`/`PipelineCacheTag` propagation and `FlushPipelineCache` on dispose. | Removed pipeline-cache tagging and flushing; restored the baseline shader disk cache path logic. |
| `src/Ryujinx.Graphics.Gpu/Shader/DiskCache/DiskCacheHostStorage.cs` and `ParallelDiskCacheLoader.cs` | Added pipeline cache tag arguments and attached them to host programs loaded from disk cache. | Removed the pipeline cache tag plumbing. |
| `src/Ryujinx.Graphics.Vulkan/VulkanRenderer.cs:41,141,572-578,1088,1099` | Created/owned the persistent pipeline cache manager and passed its tag to every `ShaderCollection`. | Removed the manager and restored baseline `CreateProgram` calls. |
| `src/Ryujinx.Graphics.GAL/IRenderer.cs`, `ShaderInfo.cs` | Exposed `PipelineCacheTag` and `FlushPipelineCache` through GAL. | Removed the added interface member and property. |

## Descriptor and buffer binding issues

| File and lines | What caused the issue | How it was fixed |
| --- | --- | --- |
| `src/Ryujinx.Graphics.Vulkan/DescriptorSetUpdater.cs:398-408` | `SetProgram` only marked uniforms/storage/textures/images dirty when the pipeline layout object changed. Switching programs with the same layout but different used bindings could leave stale or uninitialized descriptors bound. | Restored baseline unconditional descriptor dirty marking and command-buffer cache index update on `SetProgram`. |
| `src/Ryujinx.Graphics.Vulkan/DescriptorSetUpdater.cs:489,526,545-548,725` | Dirty flags were skipped when stored references compared equal, including buffer textures and buffer assignments. This could skip required rebinds after command-buffer/layout changes. | Restored baseline descriptor update paths, including unconditional buffer-texture dirty signalling. |
| `src/Ryujinx.Graphics.Vulkan/DescriptorSetUpdater.cs:220` | Feedback-loop hazard tracking was reduced to AMD RDNA3 only. | Restored baseline `Initialize` behavior. |
| `src/Ryujinx.Graphics.Vulkan/BufferHolder.cs:80` | Enabled host-memory mirrors on desktop for mapped buffers up to 256 KiB, changing buffer upload ordering. | Restored baseline mirror policy (`gd.IsTBDR` only). |
| `src/Ryujinx.Graphics.Vulkan/BufferHolder.cs:533-534` | `AreFencesForRangeSignaled` ignores command buffers that have buffer usage recorded but no fence yet (including the current unsubmitted command buffer), so mapped memory could be overwritten while still referenced. | Restored the baseline `needsFlush` check and `WaitForFences(...)` path. |
| `src/Ryujinx.Graphics.Vulkan/VertexBufferUpdater.cs:81-82` | All small vertex buffers went through `GetMirrorable`, changing which buffer/offset was bound and when data was flushed. | Restored baseline `autoBuffer.Get(...)` binding path. |
| `src/Ryujinx.Graphics.Gpu/Memory/BufferManager.cs:195,213,239,269,368-415` | GPU address/size caches for index buffers, vertex buffers, compute uniform buffers, and graphics uniform buffers skipped `TranslateAndCreateBuffer` and rebinding when a guest VA was reused with new backing or updated bounds. | Restored baseline method bodies without the VA/size early-outs. Removed the now-unneeded `InvalidateCaches`/`Rebind` additions from `GpuChannel.cs`. |
| `src/Ryujinx.Graphics.Gpu/Memory/BufferManager.cs:699` | Dynamic vertex-buffer count used `BitOperations.LeadingZeroCount` to slice the descriptor list, changing binding count behavior. | Restored passing the full vertex-buffer descriptor array as in baseline. |

## Ring buffers and command queue changes

| File and lines | What caused the issue | How it was fixed |
| --- | --- | --- |
| `src/Ryujinx.Graphics.Gpu/Memory/SupportBufferUpdater.cs:15,19,236-263` | Replaced the single support buffer with a 16 MiB ring buffer using changing offsets. Ring wrap could overwrite data still referenced by in-flight GPU work, corrupting shader support data. | Restored baseline single support-buffer update through `BufferUpdater.Commit`. |
| `src/Ryujinx.Graphics.Gpu/Engine/Threed/IbStreamer.cs:15,21,146-157,169` and `DrawManager.cs` inline index offsets | Replaced growing inline index uploads with a 16 MiB 4 KiB-aligned ring buffer. Wrap could overwrite index data still referenced by earlier draws. | Restored baseline `IbStreamer` and baseline inline-index offset handling, while keeping the new `NotifyRenderTargetsModified()` calls. |
| `src/Ryujinx.Graphics.GAL/Multithreading/ThreadedRenderer.cs:145-192,574-581` | Batched consumption exchanged `_commandCount` to zero before executing the batch. `FlushThreadedCommands()` waited on `_commandCount`, so shutdown/disposal could proceed while commands were still executing. | Restored baseline command loop and queue indexing. |

## Slow-motion fix preserved

These changes remain in place and must not be removed with the shader fix:

- `src/Ryujinx.Graphics.Gpu/Image/TextureCopyBatch.cs`: batches consecutive slice copies.
- `src/Ryujinx.Graphics.GAL/TextureCopySlice.cs`,
  `src/Ryujinx.Graphics.GAL/Multithreading/Commands/Texture/TextureCopyToSliceBatchCommand.cs`,
  `ITexture.cs`, `ThreadedTexture.cs`, `CommandHelper.cs`, `CommandType.cs`:
  new batch command path.
- `src/Ryujinx.Graphics.Vulkan/TextureCopy.cs:398` (`CopySlices`) and
  `src/Ryujinx.Graphics.Vulkan/TextureView.cs:332-384`: shared-barrier batched
  image copy/resolve.
- `src/Ryujinx.Graphics.Gpu/Image/TextureGroup.cs:84,89-94,741,766`:
  `ModifiedVersion` tracking.
- `src/Ryujinx.Graphics.Gpu/Image/TextureGroupHandle.cs:581-672`:
  batched copy and redundant deferred-copy skip via source/destination
  versions.
- `src/Ryujinx.Graphics.Gpu/Image/TextureManager.cs:520-530` and
  `DrawManager.cs` call sites: `NotifyRenderTargetsModified()` keeps the
  version tracking correct for GPU render-target writes.
- `src/Ryujinx.Graphics.Gpu/Image/Texture.cs`: `Group.NotifyModified()` calls
  after CPU texture uploads.

## Upstream 1.4.0 refresh

The missing upstream Ryubing 1.4.0 changes were merged into this fork (including
the Avalonia 12.1 UI update, per-program PTC disk cache ownership, the SDL
controller database update, and the upstream threaded-renderer reference-queue
and backend-thread-join fix). None of the slow-motion changes listed above were
reverted. The only edit in a file listed as a guardrail is the upstream
`ThreadedRenderer.cs` reference-queue thread-safety/backend-thread-join fix;
the restored command loop and queue indexing were left in place. The guardrails
below still apply.

## Guardrails for future graphics optimizations

Do not reintroduce these without device-level validation on Splatoon 2 and
Mario Kart 8 Deluxe:

- Pipeline reuse shortcuts that ignore specialization data or render-pass state.
- Skipping `SignalStateChange`/dynamic-state updates based on uninitialized
  fields or stale cached state.
- Deferring buffer rebinds without an immediate updater commit.
- Persistent cross-process Vulkan pipeline caches without validation and
  versioning.
- Skipping descriptor dirty flags on reference equality alone.
- Desktop host-memory mirroring or "fence signaled" checks that ignore the
  current command buffer.
- GPU-VA binding caches that assume guest memory backing cannot change.
- Ring-buffer uploads without guaranteed in-flight range protection.
- Batching command queue execution while `FlushThreadedCommands` still polls a
  count that is cleared before processing finishes.
