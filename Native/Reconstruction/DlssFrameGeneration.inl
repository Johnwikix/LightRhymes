// Shares the existing NGX gate, device session and Context destructor with SR/RR.
// The caller owns the command list, input/output textures, fences and presentation.
struct DlssGenerationFrame
{
    ID3D12Resource *color, *depth, *motion, *interpolated, *disable;
    uint32_t reset, hdr;
    float jitterX, jitterY, nearPlane, farPlane, fov, aspect;
    float projection[16], inverseProjection[16], clipToPrevious[16], previousToClip[16];
    float position[3], up[3], right[3], forward[3];
};
static_assert(sizeof(DlssGenerationFrame) == 376);

API int DlssGenerationCreate(ID3D12Device* device, ID3D12GraphicsCommandList* list,
    uint32_t width, uint32_t height, uint32_t renderWidth, uint32_t renderHeight, Context** output) noexcept
{
    if (!output || !device || !list || !width || !height || !renderWidth || !renderHeight) return -1;
    *output = nullptr;
    try
    {
        auto context = std::make_unique<Context>();
        context->mode = 7;
        context->device = device;
        context->outputWidth = width;
        context->outputHeight = height;
        // The lock must be released before destroying a partially initialized Context.
        NgxLock lock;
        if (!InitNgx(*context, false, true)) return -2;
        // NGX reports interpolated frames, excluding the real frame. Older
        // implementations without this capability support single interpolation.
        unsigned int count = 0;
        if (NVSDK_NGX_SUCCEED(context->parameters->Get(NVSDK_NGX_DLSSG_Parameter_MultiFrameCountMax, &count)) && count > 1)
            context->generationCountMax = count;
        NVSDK_NGX_DLSSG_Create_Params desc{};
        desc.Width = width;
        desc.Height = height;
        desc.RenderWidth = renderWidth;
        desc.RenderHeight = renderHeight;
        desc.NativeBackbufferFormat = DXGI_FORMAT_R10G10B10A2_UNORM;
        context->parameters->Set(NVSDK_NGX_Parameter_FreeMemOnReleaseFeature, 1u);
        auto result = NGX_D3D12_CREATE_DLSSG(list, 1, 1, &context->dlss, context->parameters, &desc);
        if (NVSDK_NGX_FAILED(result)) return static_cast<int>(result);
        *output = context.release();
        return 0;
    }
    catch (...) { return -3; }
}

API unsigned int DlssGenerationGetMaxMultiplier(const Context* context) noexcept
{
    return context ? context->generationCountMax + 1 : 0;
}

API int DlssGenerationEvaluateMulti(Context* context, ID3D12GraphicsCommandList* list,
    const DlssGenerationFrame* frame, unsigned int count, unsigned int index) noexcept
{
    if (!context || context->mode != 7 || !index || index > count || count > context->generationCountMax ||
        !list || !frame || !frame->color || !frame->depth || !frame->motion ||
        !frame->interpolated || !frame->disable) return -1;
    try
    {
        NVSDK_NGX_D3D12_DLSSG_Eval_Params inputs{};
        inputs.pBackbuffer = frame->color;
        inputs.pDepth = frame->depth;
        inputs.pMVecs = frame->motion;
        inputs.pOutputInterpFrame = frame->interpolated;
        inputs.pOutputDisableInterpolation = frame->disable;

        NVSDK_NGX_DLSSG_Opt_Eval_Params params{};
        params.multiFrameCount = count;
        params.multiFrameIndex = index;
        params.reset = frame->reset != 0;
        params.colorBuffersHDR = frame->hdr != 0;
        params.cameraMotionIncluded = true;
        params.motionVectorsInvalidValue = std::numeric_limits<float>::min();
        const auto depth = frame->depth->GetDesc();
        params.depthSubrectSize = params.mvecsSubrectSize = { static_cast<unsigned>(depth.Width), depth.Height };
        params.backbufferSubrectSize = params.outputInterpSubrectSize = { context->outputWidth, context->outputHeight };
        params.mvecScale[0] = 1.f / static_cast<float>(depth.Width);
        params.mvecScale[1] = 1.f / static_cast<float>(depth.Height);
        params.jitterOffset[0] = frame->jitterX;
        params.jitterOffset[1] = frame->jitterY;
        params.cameraNear = frame->nearPlane;
        params.cameraFar = frame->farPlane;
        params.cameraFOV = frame->fov;
        params.cameraAspectRatio = frame->aspect;
        for (int i = 0; i < 4; ++i) params.clipToLensClip[i][i] = 1.f;
        memcpy(params.cameraViewToClip, frame->projection, sizeof(frame->projection));
        memcpy(params.clipToCameraView, frame->inverseProjection, sizeof(frame->inverseProjection));
        memcpy(params.clipToPrevClip, frame->clipToPrevious, sizeof(frame->clipToPrevious));
        memcpy(params.prevClipToClip, frame->previousToClip, sizeof(frame->previousToClip));
        memcpy(params.cameraPos, frame->position, sizeof(frame->position));
        memcpy(params.cameraUp, frame->up, sizeof(frame->up));
        memcpy(params.cameraRight, frame->right, sizeof(frame->right));
        memcpy(params.cameraFwd, frame->forward, sizeof(frame->forward));

        NgxLock lock;
        auto result = NGX_D3D12_EVALUATE_DLSSG(list, context->dlss, context->parameters, &inputs, &params);
        return NVSDK_NGX_SUCCEED(result) ? 0 : static_cast<int>(result);
    }
    catch (...) { return -3; }
}
