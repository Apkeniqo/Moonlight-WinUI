namespace GamepadTests;

/// <summary>
/// 虚拟手柄回归测试清单。所有业务用例都直接驱动 src/Streaming 下的生产
/// GamepadInput / SdlGamepad / GamepadRouter（由 csproj 按存在链接，同一 MoonlightWinUI 命名空间），
/// 输入来自 SDL_AttachVirtualJoystick，主机侧由 GamepadBridge 桩记录。
/// 没有跳过生产输入的模式；用例清单即验收入口。
/// </summary>
internal static partial class Tests
{
    public static List<TestCase> Build()
    {
        var list = new List<TestCase>();
        void Add(string category, string name, Action body) => list.Add(new TestCase(category, name, body));

        // ---- 0. 测试替身自检（不依赖生产代码） ----
        Add("SDL 注入层自检", "DLL 为 SDL3≥3.2 且真实设备后端全部禁用", SdlIsolationSelfCheck);
        Add("SDL 注入层自检", "虚拟 Xbox/PS5：按钮/轴/扳机/双指触摸/震动回调", VirtualInjectionSelfCheck);

        // ---- 1. 枚举、类型能力、开关 ----
        Add("枚举与开关", "Xbox+PS5：Prepare 位图、Arrival 类型/能力/按钮位图、首帧中立状态", EnumerationFullFlow);
        Add("枚举与开关", "仅 Xbox：caps 无触摸板、按钮位图不含 TOUCHPAD", EnumerationOnlyXbox);
        Add("枚举与开关", "仅 PS5：caps 含 TOUCHPAD、支持按钮含 TOUCHPAD", EnumerationOnlyPs5);
        Add("枚举与开关", "开关：关闭 Xbox 只上报 PS5", SwitchXboxDisabled);
        Add("枚举与开关", "开关：关闭 PS5 只上报 Xbox", SwitchPsDisabled);
        Add("枚举与开关", "开关：两类都关 Prepare=0 且不发送", SwitchBothDisabled);

        // ---- 2. 按钮 ----
        Add("按钮", "Xbox 全按钮映射：按下/释放/再次按下逐一验证", XboxButtonMappingPressRelease);
        Add("按钮", "PS5 全按钮映射：触控板点击与四个背键完整 buttons 不含额外 MISC", Ps5ButtonsNoExtraMisc);
        Add("按钮", "Xbox 的 SDL TOUCHPAD 占位按钮被忽略", XboxTouchpadPlaceholderIgnored);
        Add("按钮", "按住不重发、组合键按位或、释放归零、状态变化合并一帧", HoldNoRepeatCombinationAndDedupe);
        Add("按钮", "MISC 多位去重：归并一位，释放其一仍保持，全部释放才清零", MiscMultiButtonDedupe);

        // ---- 3. 轴与扳机 ----
        Add("轴与扳机", "四轴极值/中点：X 直通、Y 取反饱和成正朝上", AxesExtremesAndYInversion);
        Add("轴与扳机", "四轴独立与保持不重发、回中", AxesIndependentAndNoRepeat);
        Add("轴与扳机", "扳机模拟量 0..255：未按/半程/满值/回中与独立左右", TriggersAnalogRange);

        // ---- 4. 触摸板 ----
        Add("触摸板", "单指 DOWN/MOVE/UP、压力变化、不重发、重复按下", TouchSingleFingerDownMoveUp);
        Add("触摸板", "双指并发与交错抬起、只动一指只报该指", TouchTwoFingersInterleaved);
        Add("触摸板", "越界坐标/压力钳制到 0..1", TouchClampRanges);
        Add("触摸板", "失焦 CANCEL 两指、持续失焦不重发、重聚焦重新 DOWN", TouchFocusLossCancelAndRefocus);
        Add("触摸板", "发送失败按最新样本重试（无积压队列）；UP 未确认失焦发 CANCEL；CANCEL 失败重试", TouchFailureRetriesLatestSampleAndCancel);
        Add("触摸板", "-5501 本会话禁用触摸；重连/Prepare 复位", TouchUnsupportedDisablesSessionUntilReset);

        // ---- 5. 反馈与震动 ----
        Add("反馈与震动", "四路反馈写入对应设备、无更新不重发、单槽更新不波及其他槽", FeedbackAppliedToOwnDeviceAndNoRepeat);
        Add("反馈与震动", "同值反馈立即续期；持续非零 1.25s 不提前归零（不依赖回调次数）", FeedbackSameValueAndContinuousKeepAlive);
        Add("反馈与震动", "反馈 0 停震；越界值 clamp；仅扳机非零与归零", FeedbackZeroStopsAndValuesClamped);
        Add("反馈与震动", "失焦立即停震、期间缓存最新目标不施加、重聚焦恢复最新目标", FocusLossStopsRumbleCachesAndRestoresLatest);
        Add("反馈与震动", "失焦中立（全槽 mask 不变、输入全零、不重复 Arrival）与重聚焦恢复真实状态", FocusLossNeutralInputsAndRefocusRestores);
        Add("反馈与震动", "Suspend 停震并逐槽撤销注册；再次 Tick 全部重新 Arrival 重报当前状态", SuspendStopsUnregistersAndReReports);
        Add("反馈与震动", "IsConnected=false 停震清注册不发送；重连后全部重新 Arrival、重报并恢复最新反馈", DisconnectedStopsClearsAndReconnectReReports);

        // ---- 6. 热插拔与槽位 ----
        Add("热插拔与槽位", "运行中接入（枚举节流 ~200ms 后生效）与拔出即时移除通知", HotplugAttachRuntimeAndDetach);
        Add("热插拔与槽位", "移除通知失败重试、失败期间槽位不分配；成功后释放复用", RemovalFailureRetriesAndHoldsSlot);
        Add("热插拔与槽位", "重连复用原槽并重报 Arrival 与当前完整状态", ReconnectReusesSlotAndReReportsState);
        Add("热插拔与槽位", "稳定多槽：A/B/C 中间拔出 B 不重排，新设备取最小空闲槽", StableMultiSlotNoRenumber);
        Add("热插拔与槽位", "槽满 4 个忽略第 5 个，空出后自动接入最小空闲槽并带当前状态", SlotFullIgnoresFifthThenAdmitsWhenFreed);
        Add("热插拔与槽位", "槽位隔离：输入/触摸/反馈按槽独立，一槽拔出不影响另一槽", SlotIsolation);

        // ---- 7. 健壮性 ----
        Add("健壮性", "null 日志被拒绝；日志委托抛异常不影响输入/震动/停震", NullLogRejectedAndLoggingFailureIsolated);
        Add("健壮性", "Dispose 幂等且 Dispose 后 Tick/Prepare/Suspend 安全无副作用", DisposeIsIdempotentAndSafe);
        Add("健壮性", "Prepare 重枚举：不调主机、清空并重新 Arrival/重报当前状态/触摸重新 DOWN", PrepareAgainReEnumeratesAndReReports);

        return list;
    }
}
