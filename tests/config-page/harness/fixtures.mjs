// Two complete plugin configurations. The round-trip test seeds the server with A, checks the
// page shows A, then types B in through the page and checks B is what reaches the server.
// Every setting differs between them, so a field that loads but never saves (or saves but never
// loads) cannot pass by coincidence: each boolean flips, each number moves, each text changes.

// The reasons the page ticks for a fresh install and on Reset Defaults.
export const DEFAULT_REASONS = [
    'ContainerNotSupported',
    'VideoCodecNotSupported',
    'AudioCodecNotSupported',
    'SubtitleCodecNotSupported',
    'VideoProfileNotSupported',
    'VideoLevelNotSupported',
    'VideoResolutionNotSupported',
    'VideoBitDepthNotSupported',
    'VideoFramerateNotSupported',
    'RefFramesNotSupported',
    'AnamorphicVideoNotSupported',
    'InterlacedVideoNotSupported',
    'AudioChannelsNotSupported',
    'AudioProfileNotSupported',
    'AudioSampleRateNotSupported',
    'SecondaryAudioNotSupported',
    'VideoRangeTypeNotSupported',
    'DirectPlayError'
];

// Every reason the page lists: the defaults, then the bitrate reasons, which are opt-in.
export const ALL_REASONS = [
    ...DEFAULT_REASONS,
    'ContainerBitrateExceedsLimit',
    'VideoBitrateNotSupported',
    'AudioBitrateNotSupported'
];

// Every feature is switched on in A so that each of its fields is on screen to be checked and
// edited. B switches every one of them off again, last, which is also how the test proves the
// values behind a collapsed feature still save.
export function configA(users) {
    return {
        NagHeader: 'Harness A playback title',
        NagMessage: 'Harness A: this video is being transcoded.',
        UseStickyPlaybackMessages: true,
        MessageTimeoutMs: 12000,
        EnableLogging: false,
        DelaySeconds: 7,
        EnableLoginNag: true,
        LoginNagThreshold: 6,
        ExcludeLiveTv: true,
        LoginNagTimeWindow: 'Month',
        LoginNagHeader: 'Harness A login title',
        LoginNagMessage: 'Harness A: {{transcodes}} transcodes in the last {{timewindow}}.',
        UseStickyLoginNagMessages: false,
        EnableTranscodeLimit: true,
        TranscodeLimitThreshold: 12,
        TranscodeLimitClipPath: '/media/limit-a.mp4',
        TranscodeLimitHeader: 'Harness A limit title',
        TranscodeLimitMessage: 'Harness A: over the limit of {{limit}}.',
        UseStickyTranscodeLimitMessages: true,
        EnableConcurrentTranscodeLimit: true,
        MaxConcurrentTranscodes: 2,
        UserConcurrentTranscodeLimits: [
            { UserId: users.livingroom, MaxTranscodes: 4 },
            { UserId: users.guest, MaxTranscodes: 1 }
        ],
        ConcurrentTranscodeLimitHeader: 'Harness A simultaneous title',
        ConcurrentTranscodeLimitMessage: 'Harness A: {{active}} of {{limit}} running.',
        UseStickyConcurrentTranscodeLimitMessages: false,
        EnableBrowserInstallNag: true,
        BrowserInstallUrl: 'https://example.com/client-a',
        BrowserNagStyle: 'Friendly',
        BrowserNagPosition: 'BottomLeft',
        BrowserNagTitle: 'Harness A browser title',
        BrowserNagMessage: 'Harness A browser message.',
        BrowserNagAutoCloseSeconds: 45,
        EnableMpvShimAutoSelect: true,
        AlertTranscodeReasons: ['ContainerNotSupported', 'VideoCodecNotSupported', 'AudioCodecNotSupported'],
        ReasonMessageOverrides: [
            { ReasonName: 'VideoCodecNotSupported', Message: 'Harness A override for the video codec.' }
        ],
        BitrateOverridesOnlyWhenAlone: true,
        IncludedClientPatterns: ['Jellyfin Web'],
        ExcludedClientPatterns: ['Kodi', 'Roku'],
        ExcludedUserIds: [users.guest],
        EnableMotd: true,
        MotdHeader: 'Harness A MOTD title',
        MotdMessage: 'Harness A message of the day.',
        UseStickyMotdMessages: true,
        MotdExcludedUserIds: [],
        MotdIncludedClientPatterns: ['Android'],
        MotdExcludedClientPatterns: ['Swiftfin'],
        EnablePrerolls: true,
        PrerollFolder: '/media/prerolls-a',
        PrerollChancePercent: 60,
        PrerollSessionLimit: 3,
        PrerollOncePerUser: true,
        PrerollPlayAll: false,
        PrerollRandom: true,
        PrerollExcludedUserIds: [users.guest, users.livingroom],
        PrerollIncludedClientPatterns: ['Jellyfin Android TV'],
        PrerollExcludedClientPatterns: ['Roku'],
        EnableGpuResourceGuard: true,
        GpuIndex: 1,
        GpuMemoryLimitMiB: 15000,
        GpuCheckTimeoutMilliseconds: 1500,
        NvidiaSmiPath: '/usr/bin/nvidia-smi',
        GpuGuardDeniedHeader: 'Harness A GPU title',
        GpuGuardDeniedMessage: 'Harness A GPU message.',
        UseStickyGpuGuardMessages: false,
        EnableGpuOverflow: true,
        WakeOverflowServers: true,
        OverflowWakingHeader: 'Harness A waking title',
        OverflowWakingMessage: 'Harness A: try again in a minute.',
        OverflowReadyHeader: 'Harness A ready title',
        OverflowReadyMessage: 'Harness A: play it now.',
        OverflowFailedHeader: 'Harness A failed title',
        OverflowFailedMessage: 'Harness A: it did not wake.',
        OverflowGpus: [
            { Name: 'Harness A first', ClientPath: '/config/foip/a1/ffmpeg', StatsAddress: '192.0.2.10:5051', GpuIndex: 0, MaxTranscodes: 3, MacAddress: '02:00:5e:10:00:01', WakeAddress: '192.0.2.250', AllowH264: true, AllowHevc: true, AllowAv1: false },
            { Name: 'Harness A second', ClientPath: '/config/foip/a2/ffmpeg', StatsAddress: '192.0.2.10:5051', GpuIndex: 1, MaxTranscodes: 2, MacAddress: '', WakeAddress: '', AllowH264: false, AllowHevc: true, AllowAv1: true }
        ],
        EnablePausedTranscodeReaper: true,
        PausedTranscodeTimeoutMinutes: 30,
        PausedTranscodeWarningMinutes: 3,
        PausedTranscodeWarningHeader: 'Harness A reaper title',
        PausedTranscodeWarningMessage: 'Harness A: stopping in {{minutes}} minute(s).',
        UseStickyPausedTranscodeMessages: true,
        ReapPausedDirectPlay: false,
        PausedTranscodeExcludedUserIds: [users.livingroom]
    };
}

// What the server should hold after B is typed over A and saved. The user exclusion lists are
// A's on purpose: they are edited in their own dialogs, never by the main Save.
export function configB(users) {
    return {
        ...configA(users),
        NagHeader: 'Harness B playback title',
        NagMessage: 'Harness B: still transcoding.',
        UseStickyPlaybackMessages: false,
        MessageTimeoutMs: 15000,
        EnableLogging: true,
        DelaySeconds: 9,
        EnableLoginNag: false,
        LoginNagThreshold: 8,
        ExcludeLiveTv: false,
        LoginNagTimeWindow: 'Week',
        LoginNagHeader: 'Harness B login title',
        LoginNagMessage: 'Harness B: {{transcodes}} this {{timewindow}}.',
        UseStickyLoginNagMessages: true,
        EnableTranscodeLimit: false,
        TranscodeLimitThreshold: 20,
        TranscodeLimitClipPath: '/media/limit-b.mp4',
        TranscodeLimitHeader: 'Harness B limit title',
        TranscodeLimitMessage: 'Harness B: limit {{limit}} reached.',
        UseStickyTranscodeLimitMessages: false,
        EnableConcurrentTranscodeLimit: false,
        MaxConcurrentTranscodes: 3,
        // livingroom is cleared in the page, so it falls back to the global maximum and drops out.
        UserConcurrentTranscodeLimits: [
            { UserId: users.admin, MaxTranscodes: 5 },
            { UserId: users.guest, MaxTranscodes: 2 }
        ],
        ConcurrentTranscodeLimitHeader: 'Harness B simultaneous title',
        ConcurrentTranscodeLimitMessage: 'Harness B: {{active}} active, {{limit}} allowed.',
        UseStickyConcurrentTranscodeLimitMessages: true,
        EnableBrowserInstallNag: false,
        BrowserInstallUrl: 'https://example.com/client-b',
        BrowserNagStyle: 'Aggressive',
        BrowserNagPosition: 'TopRight',
        BrowserNagTitle: 'Harness B browser title',
        BrowserNagMessage: 'Harness B browser message.',
        BrowserNagAutoCloseSeconds: 90,
        EnableMpvShimAutoSelect: false,
        // Saved in the page's own reason order, not the order they were ticked in.
        AlertTranscodeReasons: ['SubtitleCodecNotSupported', 'VideoRangeTypeNotSupported', 'DirectPlayError', 'VideoBitrateNotSupported'],
        ReasonMessageOverrides: [
            { ReasonName: 'DirectPlayError', Message: 'Harness B override for direct play errors.' }
        ],
        BitrateOverridesOnlyWhenAlone: false,
        IncludedClientPatterns: ['browser', 'Jellyfin Media Player'],
        ExcludedClientPatterns: [],
        EnableMotd: false,
        MotdHeader: 'Harness B MOTD title',
        MotdMessage: 'Harness B message of the day.',
        UseStickyMotdMessages: false,
        MotdIncludedClientPatterns: [],
        MotdExcludedClientPatterns: ['Kodi', 'Infuse'],
        EnablePrerolls: false,
        PrerollFolder: '/srv/jellyfin/prerolls-b',
        // 0 is a real value for both: never, and no limit.
        PrerollChancePercent: 0,
        PrerollSessionLimit: 0,
        PrerollOncePerUser: false,
        PrerollPlayAll: true,
        PrerollRandom: false,
        PrerollIncludedClientPatterns: [],
        PrerollExcludedClientPatterns: ['Kodi', 'Swiftfin'],
        EnableGpuResourceGuard: false,
        GpuIndex: 2,
        GpuMemoryLimitMiB: 8192,
        GpuCheckTimeoutMilliseconds: 2500,
        NvidiaSmiPath: '/opt/nvidia/bin/nvidia-smi',
        GpuGuardDeniedHeader: 'Harness B GPU title',
        GpuGuardDeniedMessage: 'Harness B GPU message.',
        UseStickyGpuGuardMessages: true,
        EnableGpuOverflow: false,
        WakeOverflowServers: false,
        OverflowWakingHeader: 'Harness B waking title',
        OverflowWakingMessage: 'Harness B: nearly there.',
        OverflowReadyHeader: 'Harness B ready title',
        OverflowReadyMessage: 'Harness B: off you go.',
        OverflowFailedHeader: 'Harness B failed title',
        OverflowFailedMessage: 'Harness B: stop waiting.',
        // The page removes A's first GPU, rewrites the second, and adds one.
        OverflowGpus: [
            { Name: 'Harness B <kept>', ClientPath: '/config/foip/b1/ffmpeg', StatsAddress: 'gpu.example:5061', GpuIndex: 2, MaxTranscodes: 5, MacAddress: '02-00-5E-10-00-02', WakeAddress: 'wake.example', AllowH264: true, AllowHevc: false, AllowAv1: true },
            { Name: '', ClientPath: '/config/foip/b2/ffmpeg', StatsAddress: '[2001:db8::1]:5051', GpuIndex: 0, MaxTranscodes: 1, MacAddress: '', WakeAddress: '192.0.2.251', AllowH264: false, AllowHevc: false, AllowAv1: false }
        ],
        EnablePausedTranscodeReaper: false,
        PausedTranscodeTimeoutMinutes: 40,
        // 0 is a real value here ("no warning"), so it must survive rather than read as unset.
        PausedTranscodeWarningMinutes: 0,
        PausedTranscodeWarningHeader: 'Harness B reaper title',
        PausedTranscodeWarningMessage: 'Harness B: {{minutes}} minute(s) left.',
        UseStickyPausedTranscodeMessages: false,
        ReapPausedDirectPlay: true
    };
}

// What gets typed when it is not simply the stored value, to exercise the page's clean-up on
// the way out: surrounding spaces trimmed, case-insensitive duplicates dropped, commas and new
// lines both accepted as separators.
export const TYPED_FOR_B = {
    NvidiaSmiPath: '  /opt/nvidia/bin/nvidia-smi  ',
    IncludedClientPatterns: 'browser\nJellyfin Media Player\nBROWSER',
    MotdExcludedClientPatterns: 'Kodi, kodi\nInfuse',
    TranscodeLimitClipPath: '  /media/limit-b.mp4  ',
    PrerollFolder: '  /srv/jellyfin/prerolls-b  ',
    PrerollExcludedClientPatterns: 'Kodi,\nSwiftfin, swiftfin'
};

// Every field on the page and the setting it edits, grouped by the tab it lives on. A `toggle`
// is a feature's on/off switch: it shows and hides `options`, and is set last in its tab so the
// fields it would hide have been filled first.
export const FIELDS = [
    { tab: 'playback', id: 'txtNagHeader', prop: 'NagHeader', kind: 'text' },
    { tab: 'playback', id: 'txtNagMessage', prop: 'NagMessage', kind: 'text' },
    { tab: 'playback', id: 'chkUseStickyPlaybackMessages', prop: 'UseStickyPlaybackMessages', kind: 'checkbox' },
    { tab: 'playback', id: 'txtDelaySeconds', prop: 'DelaySeconds', kind: 'number' },
    { tab: 'playback', id: 'txtMessageTimeout', prop: 'MessageTimeoutMs', kind: 'number' },
    { tab: 'playback', id: 'chkEnableLogging', prop: 'EnableLogging', kind: 'checkbox' },
    { tab: 'playback', id: 'chkExcludeLiveTv', prop: 'ExcludeLiveTv', kind: 'checkbox' },
    { tab: 'playback', id: 'chkBitrateOverridesOnlyWhenAlone', prop: 'BitrateOverridesOnlyWhenAlone', kind: 'checkbox' },
    { tab: 'playback', id: 'txtIncludedClientPatterns', prop: 'IncludedClientPatterns', kind: 'patterns' },
    { tab: 'playback', id: 'txtExcludedClientPatterns', prop: 'ExcludedClientPatterns', kind: 'patterns' },

    { tab: 'prerolls', id: 'txtPrerollFolder', prop: 'PrerollFolder', kind: 'text' },
    { tab: 'prerolls', id: 'txtPrerollChancePercent', prop: 'PrerollChancePercent', kind: 'number' },
    { tab: 'prerolls', id: 'txtPrerollSessionLimit', prop: 'PrerollSessionLimit', kind: 'number' },
    { tab: 'prerolls', id: 'chkPrerollOncePerUser', prop: 'PrerollOncePerUser', kind: 'checkbox' },
    { tab: 'prerolls', id: 'chkPrerollPlayAll', prop: 'PrerollPlayAll', kind: 'checkbox' },
    { tab: 'prerolls', id: 'chkPrerollRandom', prop: 'PrerollRandom', kind: 'checkbox' },
    { tab: 'prerolls', id: 'txtPrerollIncludedClientPatterns', prop: 'PrerollIncludedClientPatterns', kind: 'patterns' },
    { tab: 'prerolls', id: 'txtPrerollExcludedClientPatterns', prop: 'PrerollExcludedClientPatterns', kind: 'patterns' },
    { tab: 'prerolls', id: 'chkEnablePrerolls', prop: 'EnablePrerolls', kind: 'toggle', options: 'prerollOptions' },

    { tab: 'browser', id: 'txtBrowserInstallUrl', prop: 'BrowserInstallUrl', kind: 'text' },
    { tab: 'browser', id: 'selectBrowserNagStyle', prop: 'BrowserNagStyle', kind: 'select' },
    { tab: 'browser', id: 'selectBrowserNagPosition', prop: 'BrowserNagPosition', kind: 'select' },
    { tab: 'browser', id: 'txtBrowserNagTitle', prop: 'BrowserNagTitle', kind: 'text' },
    { tab: 'browser', id: 'txtBrowserNagMessage', prop: 'BrowserNagMessage', kind: 'text' },
    { tab: 'browser', id: 'txtBrowserNagAutoCloseSeconds', prop: 'BrowserNagAutoCloseSeconds', kind: 'number' },
    { tab: 'browser', id: 'chkEnableBrowserInstallNag', prop: 'EnableBrowserInstallNag', kind: 'toggle', options: 'browserInstallNagOptions' },
    { tab: 'browser', id: 'chkEnableMpvShimAutoSelect', prop: 'EnableMpvShimAutoSelect', kind: 'checkbox' },

    { tab: 'login', id: 'txtLoginNagThreshold', prop: 'LoginNagThreshold', kind: 'number' },
    { tab: 'login', id: 'selectLoginNagTimeWindow', prop: 'LoginNagTimeWindow', kind: 'select' },
    { tab: 'login', id: 'txtLoginNagHeader', prop: 'LoginNagHeader', kind: 'text' },
    { tab: 'login', id: 'txtLoginNagMessage', prop: 'LoginNagMessage', kind: 'text' },
    { tab: 'login', id: 'chkUseStickyLoginNagMessages', prop: 'UseStickyLoginNagMessages', kind: 'checkbox' },
    { tab: 'login', id: 'chkEnableLoginNag', prop: 'EnableLoginNag', kind: 'checkbox' },

    { tab: 'limit', id: 'txtTranscodeLimitThreshold', prop: 'TranscodeLimitThreshold', kind: 'number' },
    { tab: 'limit', id: 'txtTranscodeLimitClipPath', prop: 'TranscodeLimitClipPath', kind: 'text' },
    { tab: 'limit', id: 'txtTranscodeLimitHeader', prop: 'TranscodeLimitHeader', kind: 'text' },
    { tab: 'limit', id: 'txtTranscodeLimitMessage', prop: 'TranscodeLimitMessage', kind: 'text' },
    { tab: 'limit', id: 'chkUseStickyTranscodeLimitMessages', prop: 'UseStickyTranscodeLimitMessages', kind: 'checkbox' },
    { tab: 'limit', id: 'chkEnableTranscodeLimit', prop: 'EnableTranscodeLimit', kind: 'toggle', options: 'transcodeLimitOptions' },

    { tab: 'simultaneous', id: 'txtMaxConcurrentTranscodes', prop: 'MaxConcurrentTranscodes', kind: 'number' },
    { tab: 'simultaneous', id: 'txtConcurrentTranscodeLimitHeader', prop: 'ConcurrentTranscodeLimitHeader', kind: 'text' },
    { tab: 'simultaneous', id: 'txtConcurrentTranscodeLimitMessage', prop: 'ConcurrentTranscodeLimitMessage', kind: 'text' },
    { tab: 'simultaneous', id: 'chkUseStickyConcurrentTranscodeLimitMessages', prop: 'UseStickyConcurrentTranscodeLimitMessages', kind: 'checkbox' },
    { tab: 'simultaneous', id: 'chkEnableConcurrentTranscodeLimit', prop: 'EnableConcurrentTranscodeLimit', kind: 'toggle', options: 'concurrentTranscodeLimitOptions' },

    { tab: 'gpu', id: 'txtGpuIndex', prop: 'GpuIndex', kind: 'number' },
    { tab: 'gpu', id: 'txtGpuMemoryLimit', prop: 'GpuMemoryLimitMiB', kind: 'number' },
    { tab: 'gpu', id: 'txtGpuCheckTimeoutMs', prop: 'GpuCheckTimeoutMilliseconds', kind: 'number' },
    { tab: 'gpu', id: 'txtNvidiaSmiPath', prop: 'NvidiaSmiPath', kind: 'text' },
    { tab: 'gpu', id: 'txtGpuGuardDeniedHeader', prop: 'GpuGuardDeniedHeader', kind: 'text' },
    { tab: 'gpu', id: 'txtGpuGuardDeniedMessage', prop: 'GpuGuardDeniedMessage', kind: 'text' },
    { tab: 'gpu', id: 'chkUseStickyGpuGuardMessages', prop: 'UseStickyGpuGuardMessages', kind: 'checkbox' },
    { tab: 'gpu', id: 'chkWakeOverflowServers', prop: 'WakeOverflowServers', kind: 'checkbox' },
    { tab: 'gpu', id: 'txtOverflowWakingHeader', prop: 'OverflowWakingHeader', kind: 'text' },
    { tab: 'gpu', id: 'txtOverflowWakingMessage', prop: 'OverflowWakingMessage', kind: 'text' },
    { tab: 'gpu', id: 'txtOverflowReadyHeader', prop: 'OverflowReadyHeader', kind: 'text' },
    { tab: 'gpu', id: 'txtOverflowReadyMessage', prop: 'OverflowReadyMessage', kind: 'text' },
    { tab: 'gpu', id: 'txtOverflowFailedHeader', prop: 'OverflowFailedHeader', kind: 'text' },
    { tab: 'gpu', id: 'txtOverflowFailedMessage', prop: 'OverflowFailedMessage', kind: 'text' },
    // Before the guard's own switch, which hides this one.
    { tab: 'gpu', id: 'chkEnableGpuOverflow', prop: 'EnableGpuOverflow', kind: 'toggle', options: 'gpuOverflowOptions' },
    { tab: 'gpu', id: 'chkEnableGpuResourceGuard', prop: 'EnableGpuResourceGuard', kind: 'toggle', options: 'gpuGuardOptions' },

    { tab: 'reaper', id: 'txtPausedTranscodeTimeoutMinutes', prop: 'PausedTranscodeTimeoutMinutes', kind: 'number' },
    { tab: 'reaper', id: 'txtPausedTranscodeWarningMinutes', prop: 'PausedTranscodeWarningMinutes', kind: 'number' },
    { tab: 'reaper', id: 'txtPausedTranscodeWarningHeader', prop: 'PausedTranscodeWarningHeader', kind: 'text' },
    { tab: 'reaper', id: 'txtPausedTranscodeWarningMessage', prop: 'PausedTranscodeWarningMessage', kind: 'text' },
    { tab: 'reaper', id: 'chkUseStickyPausedTranscodeMessages', prop: 'UseStickyPausedTranscodeMessages', kind: 'checkbox' },
    { tab: 'reaper', id: 'chkReapPausedDirectPlay', prop: 'ReapPausedDirectPlay', kind: 'checkbox' },
    { tab: 'reaper', id: 'chkEnablePausedTranscodeReaper', prop: 'EnablePausedTranscodeReaper', kind: 'toggle', options: 'pausedReaperOptions' },

    { tab: 'motd', id: 'txtMotdHeader', prop: 'MotdHeader', kind: 'text' },
    { tab: 'motd', id: 'txtMotdMessage', prop: 'MotdMessage', kind: 'text' },
    { tab: 'motd', id: 'chkUseStickyMotdMessages', prop: 'UseStickyMotdMessages', kind: 'checkbox' },
    { tab: 'motd', id: 'txtMotdIncludedClientPatterns', prop: 'MotdIncludedClientPatterns', kind: 'patterns' },
    { tab: 'motd', id: 'txtMotdExcludedClientPatterns', prop: 'MotdExcludedClientPatterns', kind: 'patterns' },
    { tab: 'motd', id: 'chkEnableMotd', prop: 'EnableMotd', kind: 'toggle', options: 'motdOptions' }
];

// Settings the page edits with something other than a single field. Each has its own test.
export const COMPOSITE_SETTINGS = {
    AlertTranscodeReasons: 'playback',
    ReasonMessageOverrides: 'playback',
    UserConcurrentTranscodeLimits: 'simultaneous',
    OverflowGpus: 'gpu'
};

// The four user exclusion lists, each edited in its own dialog and saved by that dialog.
export const EXCLUSION_DIALOGS = [
    {
        prop: 'ExcludedUserIds',
        tab: 'playback',
        open: 'btnManageExclusions',
        modal: 'userExclusionModal',
        list: 'userExclusionList',
        selectAll: 'btnUsersSelectAll',
        reset: 'btnUsersResetDefaults',
        clearAll: 'btnUsersClearAll',
        save: 'btnSaveExclusions',
        cancel: 'btnCancelExclusions',
        savedMessage: count => `${count} user(s) excluded from nag messages.`
    },
    {
        prop: 'MotdExcludedUserIds',
        tab: 'motd',
        open: 'btnManageMotdExclusions',
        modal: 'motdUserExclusionModal',
        list: 'motdUserExclusionList',
        selectAll: 'btnMotdUsersSelectAll',
        reset: 'btnMotdUsersResetDefaults',
        clearAll: 'btnMotdUsersClearAll',
        save: 'btnSaveMotdExclusions',
        cancel: 'btnCancelMotdExclusions',
        savedMessage: count => `${count} user(s) excluded from the MOTD.`
    },
    {
        prop: 'PrerollExcludedUserIds',
        tab: 'prerolls',
        open: 'btnManagePrerollExclusions',
        modal: 'prerollUserExclusionModal',
        list: 'prerollUserExclusionList',
        selectAll: 'btnPrerollUsersSelectAll',
        reset: 'btnPrerollUsersResetDefaults',
        clearAll: 'btnPrerollUsersClearAll',
        save: 'btnSavePrerollExclusions',
        cancel: 'btnCancelPrerollExclusions',
        savedMessage: count => `${count} user(s) excluded from pre-rolls.`
    },
    {
        prop: 'PausedTranscodeExcludedUserIds',
        tab: 'reaper',
        open: 'btnManagePausedTranscodeExclusions',
        modal: 'pausedTranscodeUserExclusionModal',
        list: 'pausedTranscodeUserExclusionList',
        selectAll: 'btnPausedTranscodeUsersSelectAll',
        reset: 'btnPausedTranscodeUsersResetDefaults',
        clearAll: 'btnPausedTranscodeUsersClearAll',
        save: 'btnSavePausedTranscodeExclusions',
        cancel: 'btnCancelPausedTranscodeExclusions',
        savedMessage: count => `${count} user(s) excluded from the paused transcode reaper.`
    }
];
