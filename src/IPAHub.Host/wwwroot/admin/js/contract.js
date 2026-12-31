/* IPAHub admin: the API contract as the admin UI uses it (docs/api-contract.md, src/IPAHub.Contracts/AdminContracts.cs,
   src/IPAHub.Domain/Enums.cs, src/IPAHub.Host/Shared/Policies.cs). Everything the UI assumes about the server lives here,
   and every value list mirrors a C# constant class; a unit test (AdminContractParityTests) fails when they drift. */
(function () {
  'use strict';

  function freezeAll(list) { return Object.freeze(list.map(function (x) { return Object.freeze(x); })); }
  function freezeMap(map) { Object.keys(map).forEach(function (k) { Object.freeze(map[k]); }); return Object.freeze(map); }

  var roles = Object.freeze(['Owner', 'Operator', 'Moderator', 'Auditor']);

  window.IHContract = Object.freeze({
    apiBase: '/api/v1',
    csrfHeader: 'X-CSRF-Token',
    correlationHeader: 'X-Correlation-Id',
    reasonMinLength: 3,
    pageLimit: 50,

    roles: roles,
    /* Each text must match Policies.cs and the page policies below (AdminContractParityTests.ScopeHelp). */
    roleHelp: Object.freeze({
      Owner: 'Everything, including users, API keys, settings, notification channels, proxies, GitHub tokens, Telegram and restarts.',
      Operator: 'Sources, discovery, jobs, incidents and publications, plus catalog moderation and reports. Not the Owner-only areas.',
      Moderator: 'Catalog moderation and reports, plus read-only access to the other admin pages except Users and API keys.',
      Auditor: 'Read-only access to the admin pages, except Catalog and Users and API keys.'
    }),

    /* Policies.cs: Owner satisfies every policy. "signedIn" is any authenticated user (own account pages). */
    policies: Object.freeze({
      signedIn: null,
      read: Object.freeze(['Owner', 'Operator', 'Moderator', 'Auditor']),
      operate: Object.freeze(['Owner', 'Operator']),
      moderate: Object.freeze(['Owner', 'Operator', 'Moderator']),
      publish: Object.freeze(['Owner', 'Operator']),
      owner: Object.freeze(['Owner'])
    }),

    /* Navigation. A page is shown only to roles that satisfy its policy (the server enforces it regardless). */
    pages: freezeAll([
      { id: 'overview', href: '/admin/index.html', label: 'Overview', icon: 'LayoutDashboard', policy: 'read' },
      { id: 'sources', href: '/admin/sources.html', label: 'Sources', icon: 'Database', policy: 'read' },
      { id: 'discovery', href: '/admin/discovery.html', label: 'Discovery queue', icon: 'Radar', policy: 'read' },
      { id: 'catalog', href: '/admin/catalog.html', label: 'Catalog', icon: 'Library', policy: 'moderate' },
      { id: 'reports', href: '/admin/reports.html', label: 'Reports', icon: 'Flag', policy: 'read' },
      { id: 'downloads', href: '/admin/downloads.html', label: 'Download health', icon: 'Link2', policy: 'read' },
      { id: 'files', href: '/admin/files.html', label: 'App files', icon: 'FileSearch', policy: 'read' },
      { id: 'publications', href: '/admin/publications.html', label: 'Publications', icon: 'Package', policy: 'read' },
      { id: 'jobs', href: '/admin/jobs.html', label: 'Jobs', icon: 'ListChecks', policy: 'read' },
      { id: 'notifications', href: '/admin/notifications.html', label: 'Notifications', icon: 'Bell', policy: 'read' },
      { id: 'proxies', href: '/admin/proxies.html', label: 'Proxies and tokens', icon: 'Waypoints', policy: 'read' },
      { id: 'telegram', href: '/admin/telegram.html', label: 'Telegram', icon: 'Send', policy: 'read' },
      { id: 'incidents', href: '/admin/incidents.html', label: 'Incidents', icon: 'Siren', policy: 'read' },
      { id: 'audit', href: '/admin/audit.html', label: 'Audit log', icon: 'ScrollText', policy: 'read' },
      { id: 'backups', href: '/admin/backups.html', label: 'Backups', icon: 'HardDrive', policy: 'read' },
      { id: 'settings', href: '/admin/settings.html', label: 'Settings', icon: 'Settings', policy: 'read' },
      { id: 'users', href: '/admin/users.html', label: 'Users and API keys', icon: 'Users', policy: 'owner' },
      { id: 'account', href: '/admin/account.html', label: 'Your account', icon: 'UserCog', policy: 'signedIn' },
      { id: 'mfa', href: '/admin/mfa.html', label: 'Two-factor sign-in', icon: 'ShieldCheck', policy: 'signedIn' }
    ]),

    /* The page a session that must change its password is sent to (MeDto.mustChangePassword, LoginResponse.mustChangePassword).
       The server answers every other admin and auth call with 403 and code authErrors 'password_change_required'. */
    accountPage: '/admin/account.html',
    passwordChangeRequiredCode: 'password_change_required',

    /* Domain enums (stored and serialized by name). */
    sourceStatuses: Object.freeze(['Discovered', 'Validating', 'PendingApproval', 'Active', 'Degraded', 'Offline', 'Disabled', 'Quarantined', 'Retired']),
    trustStates: Object.freeze(['Unreviewed', 'PublisherVerified', 'CommunityReviewed', 'Quarantined', 'Blocked']),
    rightsStates: Object.freeze(['Unknown', 'Permitted', 'Restricted', 'Revoked']),
    sourceFormats: Object.freeze(['Unknown', 'AltStore', 'ESign', 'Scarlet', 'GitHubReleases', 'GitLabReleases', 'Telegram']),
    modifications: Object.freeze(['Unknown', 'Original', 'OpenSource', 'Modified']),
    provenanceStates: Object.freeze(['Unverified', 'PublisherClaimed', 'Verified', 'Conflicting']),
    categories: Object.freeze(['Unknown', 'Games', 'Apps', 'Emulators', 'Utilities', 'DeveloperTools']),
    linkStates: Object.freeze(['Unknown', 'Available', 'Unavailable', 'Expired', 'Blocked']),
    appFileStates: Object.freeze(['Waiting', 'Listed', 'SameApp', 'OtherSource', 'Quarantined', 'Rejected', 'Unreadable']),
    jobStates: Object.freeze(['Pending', 'Leased', 'Succeeded', 'Failed', 'Cancelled', 'Dead']),
    jobTypes: Object.freeze(['FetchSource', 'Discovery', 'Publish', 'MirrorPublish', 'DownloadCheck', 'Retention', 'NotificationDelivery', 'QualityScore', 'TelegramSync']),
    candidateStates: Object.freeze(['Discovered', 'Validating', 'PendingReview', 'Approved', 'Rejected', 'Duplicate']),
    candidateFinalStates: Object.freeze(['Approved', 'Rejected', 'Duplicate']),
    publicationStates: Object.freeze(['Building', 'Validated', 'Current', 'Superseded', 'Failed', 'RolledBack']),

    /* SourceVisibilities: AdminSourceDto.visibility and the visibility of CreateSourceRequest, UpdateSourceRequest and
       ApproveCandidateRequest (names of the SourceVisibility enum). An Unlisted source is held to the same rights rule but
       never appears on a public surface; it exports only through its private feed address. */
    sourceVisibilities: Object.freeze(['Listed', 'Unlisted']),

    /* PublicationPolicy.SourceMeetsRightsRule, the rule a source must meet before its private feed answers (and before a
       Listed source is published): status one of rightsRuleStatuses, trust not one of rightsRuleExcludedTrust, rights equal
       to rightsRulePermitted. AdminContractParityTests compares it with the C# rule for every combination. */
    rightsRuleStatuses: Object.freeze(['Active', 'Degraded', 'Offline']),
    rightsRuleExcludedTrust: Object.freeze(['Quarantined', 'Blocked']),
    rightsRulePermitted: 'Permitted',

    /* InstallerKeys.All (src/IPAHub.Contracts/PublicContracts.cs), in that order, with the names the admin pages show.
       POST /admin/sources/{id}/feed-token (admin.owner) ReasonRequest -> PrivateFeedCreatedDto { sourceId, token, prefix,
       createdAt, rotated, feeds[ { installer, url, addLink } ] }, the only answer that ever carries the token; POST
       /admin/sources/{id}/feed-token/revoke (admin.operate) ReasonRequest -> AdminSourceDto. */
    installerKeys: Object.freeze(['altstore', 'sidestore', 'livecontainer', 'feather', 'esign', 'ksign', 'scarlet']),
    installerNames: freezeMap({
      altstore: 'AltStore',
      sidestore: 'SideStore',
      livecontainer: 'LiveContainer',
      feather: 'Feather',
      esign: 'ESign',
      ksign: 'KSign',
      scarlet: 'Scarlet'
    }),

    /* Source statuses an administrator sets that stop polling or publication; changing to them needs confirmation. */
    destructiveSourceStatuses: Object.freeze(['Disabled', 'Quarantined', 'Retired']),

    /* ------------------------------------------------------------------------------------------------------------
       Enum-like string values of the admin and auth API (src/IPAHub.Contracts/AdminContracts.cs, docs/api-contract.md).
       Each list below is identical to the C# constant class named next to it; AdminContractParityTests enforces it. */

    /* ListingEligibilities: eligibility of one version-source observation. */
    listingEligibilities: Object.freeze(['PendingReview', 'Eligible', 'Excluded', 'Absent', 'TakenDown']),

    /* ApprovalTrustStates: the trust a candidate can be approved with (POST /admin/candidates/{id}/approve). Quarantined and
       Blocked are refused: reject the candidate instead. */
    approvalTrustStates: Object.freeze(['Unreviewed', 'PublisherVerified', 'CommunityReviewed']),

    /* SourceBulkActions: POST /admin/sources/bulk. */
    bulkActions: Object.freeze(['enable', 'disable', 'quarantine', 'retire', 'refresh', 'set-rights', 'set-trust', 'set-visibility']),
    /* SourceBulkActions.WithValue: the actions that take BulkSourceRequest.value. */
    bulkActionsWithValue: Object.freeze(['set-rights', 'set-trust', 'set-visibility']),
    bulkActionInfo: freezeMap({
      enable: { label: 'Enable', effect: 'Enabled sources return to normal polling and can be published again if their rights allow it.' },
      disable: { label: 'Disable', effect: 'Disabled sources stop polling. Their listings stop being published at the next publication.' },
      quarantine: { label: 'Quarantine', effect: 'Quarantined sources stop being published until an administrator reviews them again.', destructive: true },
      retire: { label: 'Retire', effect: 'Retired sources stop polling permanently and their listings leave the catalog at the next publication.', destructive: true },
      refresh: { label: 'Refresh now', effect: 'A fetch job is queued for each affected source.' },
      'set-rights': { label: 'Set rights', effect: 'Each affected source gets the chosen rights, exactly as editing it one by one would. Only Permitted sources are published; any other rights take their listings off the catalog at the next publication.' },
      'set-trust': { label: 'Set trust', effect: 'Each affected source gets the chosen trust, exactly as editing it one by one would. Quarantined and Blocked sources stop being published.' },
      'set-visibility': { label: 'Set visibility', effect: 'Each affected source gets the chosen visibility, exactly as editing it one by one would. Unlisted sources leave the public site now; Listed sources lose their private feed address.' }
    }),

    /* ModerationActions: ModerationRequest.Action. */
    moderationActions: Object.freeze(['exclude', 'include', 'takedown', 'restore']),
    moderationActionInfo: freezeMap({
      exclude: { label: 'Exclude', effect: 'The target stops being published at the next publication. Nothing is deleted.', destructive: true },
      include: { label: 'Include', effect: 'A previous exclusion is lifted; the target is published again if every other rule allows it.' },
      takedown: { label: 'Take down', effect: 'Emergency removal: a publication is queued at once and the target cannot come back through a rollback until it is restored.', destructive: true },
      restore: { label: 'Restore', effect: 'A previous takedown is lifted; the target is published again if every other rule allows it.' }
    }),

    /* ModerationTargetTypes: ModerationRequest.TargetType. An observation is addressed by its download link id. */
    moderationTargetTypes: Object.freeze(['observation', 'version', 'variant', 'application', 'source']),
    moderationTargetInfo: freezeMap({
      observation: { label: 'Observation (download link ID)', noun: 'observation' },
      version: { label: 'Version', noun: 'version' },
      variant: { label: 'Variant', noun: 'variant' },
      application: { label: 'Application', noun: 'application' },
      source: { label: 'Source (every listing it provides)', noun: 'source' }
    }),

    /* ReportStates: ReportDto.State; ResolveReportRequest.State is one of reportClosedStates. */
    reportStates: Object.freeze(['Open', 'Resolved', 'Dismissed', 'Duplicate']),
    reportClosedStates: Object.freeze(['Resolved', 'Dismissed', 'Duplicate']),
    reportOpenState: 'Open',
    reportStateHelp: freezeMap({
      Resolved: 'Resolved (action taken or correction made)',
      Dismissed: 'Dismissed (no action needed)',
      Duplicate: 'Duplicate (already reported)'
    }),

    /* ReportKinds: ReportDto.Kind. */
    reportKinds: Object.freeze(['abuse', 'correction', 'takedown', 'broken_link', 'other']),

    /* ReportTargetTypes: ReportDto.TargetType, and the moderation target each one maps to (ReportTargetTypes.ModerationTarget). */
    reportTargetTypes: Object.freeze(['application', 'variant', 'version', 'source', 'download']),
    reportTargetModeration: freezeMap({ application: 'application', variant: 'variant', version: 'version', source: 'source', download: 'observation' }),

    /* IncidentStates and IncidentSeverities: IncidentDto. */
    incidentStates: Object.freeze(['Open', 'Resolved']),
    incidentOpenState: 'Open',
    incidentSeverities: Object.freeze(['Warning', 'Major', 'Critical']),

    /* BackupStates and RestoreStatuses: BackupDto (written by deploy/backup.sh and deploy/restore-drill.sh). */
    backupStates: Object.freeze(['Succeeded', 'Failed']),
    restoreStatuses: Object.freeze(['Passed', 'Failed']),

    /* ApiKeyScopeNames: CreateApiKeyRequest.Scopes. A key is authorized by its scopes alone (ApiKeyScopes.Grants): every
       admin scope allows read-only admin access, each other admin scope allows only its own actions, scopes never include
       one another, keys carry no roles and no key can do an Owner-only action. */
    apiKeyScopes: Object.freeze(['quota.high', 'admin.read', 'admin.operate', 'admin.moderate', 'admin.publish', 'admin.settings']),
    apiKeyScopeHelp: freezeMap({
      'quota.high': 'Higher rate limits on the public API. No admin access.',
      'admin.read': 'Read-only admin access. No changes.',
      'admin.operate': 'Sources, discovery, jobs and incidents, plus read-only admin access.',
      'admin.moderate': 'Catalog moderation and reports, plus read-only admin access.',
      'admin.publish': 'Generate, roll back and resume publications, plus read-only admin access.',
      'admin.settings': 'Change settings, except those for sign-in, API keys and the shrink check, plus read-only admin access.'
    }),

    /* Outbound proxies (src/IPAHub.Contracts/ProxyContracts.cs). Reading is admin.read; every change is Owner only. A
       proxy's login is write-only. */
    proxyRoutes: Object.freeze({ proxies: '/admin/proxies' }),
    proxySchemes: Object.freeze(['http', 'https', 'socks4', 'socks4a', 'socks5']),
    proxyRunKinds: Object.freeze(['import', 'check', 'prune']),
    proxyImportTextMaxLength: 1048576,
    proxyImportUrlsMax: 10,

    /* GitHub API tokens (src/IPAHub.Contracts/GitHubTokenContracts.cs). The token is write-only; changes are Owner only. */
    gitHubTokenRoutes: Object.freeze({ tokens: '/admin/github-tokens' }),
    gitHubTokenPattern: '^(ghp_|github_pat_)[A-Za-z0-9_]{20,240}$',
    gitHubTokenNameMaxLength: 100,
    gitHubTokenMaxLength: 255,

    /* Telegram channels as sources (src/IPAHub.Contracts/TelegramContracts.cs). The sign-in and the storage keys are
       write-only; changes are Owner only. */
    telegramRoutes: Object.freeze({ telegram: '/admin/telegram' }),
    telegramSignInSteps: Object.freeze(['code', 'password', 'done']),
    telegramJoinResults: Object.freeze(['joined', 'already-joined', 'requested']),
    telegramFileStates: Object.freeze(['waiting', 'unreadable', 'linked', 'stored', 'to-copy', 'not-copied', 'too-large', 'storage-full']),
    telegramStorageModes: Object.freeze(['Telegram', 'Cloudflare', 'Both']),
    telegramPaces: Object.freeze(['Smart', 'Fixed', 'Rapid']),
    telegramStorageSetting: 'Telegram:Storage',
    telegramSecretMaxLength: 200,
    telegramApiHashPattern: '^[0-9a-f]{32}$',
    telegramAccountIdPattern: '^[0-9a-f]{32}$',
    telegramBucketPattern: '^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$',
    telegramKeyPattern: '^[A-Za-z0-9]{16,128}$',

    /* NotificationChannelKinds: NotificationChannelDto.Kind. */
    notificationKinds: Object.freeze(['Telegram', 'Discord']),

    /* Notification channels (src/IPAHub.Contracts/NotificationContracts.cs). The list is admin.read; every write and the
       test message are Owner only. The secret (Telegram bot token or Discord webhook URL) is write-only: ChannelDto
       carries hasSecret, secretHint and secretUpdatedAt, never the value. A legacy secretRef is shown read-only.
       Routes are under apiBase:
         GET    channels                    -> ChannelDto[]
         POST   channels                    CreateChannelRequest -> 201 ChannelDto
         PATCH  channels/{id}               UpdateChannelRequest (secret null = keep) -> ChannelDto
         DELETE channels/{id}?reason=...    -> 204
         POST   channels/{id}/test          { reason } -> ChannelTestResultDto { delivered, error } */
    notificationRoutes: Object.freeze({
      channels: '/admin/notifications/channels'
    }),
    /* NotificationEvents: the event types the server emits and a channel can subscribe to. */
    notificationEvents: Object.freeze(['incident.opened', 'incident.resolved']),
    notificationEventHelp: freezeMap({
      'incident.opened': 'An incident is opened, or an open incident becomes more severe.',
      'incident.resolved': 'An incident is resolved.'
    }),
    /* Client-side shape checks only; the server validates again and is authoritative. */
    notificationTelegramTokenPattern: '^[0-9]{5,12}:[A-Za-z0-9_-]{30,64}$',
    notificationTelegramChatPattern: '^(-?[0-9]{1,20}|@[A-Za-z][A-Za-z0-9_]{4,31})$',
    notificationDiscordWebhookPattern: '^https://(discord\\.com|discordapp\\.com)/api/webhooks/[0-9]{1,25}/[A-Za-z0-9_-]{20,100}$',
    notificationSecretMaxLength: 512,
    /* NotificationLimits: the channel name column is VARCHAR(100), narrower than nameMaxLength. */
    notificationNameMaxLength: 100,
    notificationTargetMaxLength: 200,
    /* Short error categories of a failed test message (DeliveryResult.Error); http_NNN and network_* are prefixes. */
    notificationDeliveryErrorMessages: freezeMap({
      unsupported_channel_kind: 'This channel kind is not supported.',
      secret_ref_not_allowed: 'The legacy secret reference is not allowed. Replace the secret.',
      secret_missing: 'No secret is set for this channel. Replace the secret.',
      secret_undecryptable: 'The stored secret can no longer be decrypted (for example after the key ring was lost). Replace the secret.',
      secret_invalid: 'The secret does not have the expected format. Replace the secret.',
      target_invalid: 'The chat id is not valid. Edit the channel and correct it.',
      destination_not_allowed: 'The destination is not an allowed Telegram or Discord address.',
      rate_limited: 'Telegram or Discord is rate limiting this channel. Try again in a minute.',
      timeout: 'Telegram or Discord did not answer in time.',
      channel_disabled: 'The channel is disabled.'
    }),

    /* LoginErrors: LoginResponse.Error (sent with 401; a successful sign-in is 200 with success true). */
    loginErrors: Object.freeze(['invalid_credentials', 'mfa_required', 'invalid_code']),
    loginErrorMessages: freezeMap({
      invalid_credentials: 'Sign-in failed. Check your user name and password. If two-factor sign-in is on for your account, enter the current code from your authenticator app together with your password.',
      mfa_required: 'Two-factor sign-in is on for this account. Enter the code from your authenticator app.',
      invalid_code: 'That code was not accepted. Wait for the next code and try again.'
    }),

    /* AuthErrors: the "code" of problem details from POST /auth/password, the user admin routes and the must-change gate. */
    authErrors: Object.freeze(['invalid_current_password', 'invalid_code', 'weak_password', 'password_change_required']),
    authErrorMessages: freezeMap({
      invalid_current_password: 'Your current password is not correct.',
      invalid_code: 'That code was not accepted. Enter a current code from your authenticator app; each code works once.',
      weak_password: 'Choose a stronger password.',
      password_change_required: 'Choose a new password to continue.'
    }),

    /* PasswordRules: the password policy the server enforces for new users, owner resets and your own change. */
    passwordMinLength: 12,
    passwordMaxLength: 256,

    /* SourceSettingsKeys: the keys allowed in a source's SettingsJson, in their documented order (GitHub and GitLab releases need
       bundleId; the UI also asks for name). */
    sourceSettingsKeys: Object.freeze(['bundleId', 'name', 'developer', 'subtitle', 'description', 'iconUrl', 'category', 'modification', 'includePrereleases', 'assetPattern']),
    sourceSettingsFormats: Object.freeze(['GitHubReleases', 'GitLabReleases']),

    /* IngestionService.SuspiciousShrink: the AdminFetchSampleDto.errorCode of a fetch whose document was not applied because
       it lost too many listings. An Owner accepts it with POST /admin/sources/{id}/accept-shrink (admin.owner)
       AcceptShrinkRequest { contentHash, reason } -> ShrinkAcceptanceDto { sourceId, contentHash, fetchQueued }, where
       contentHash is that history row's contentHash (ShrinkAcceptanceService.ContentHashLength lowercase hex characters). */
    shrinkErrorCode: 'suspicious_shrink',
    contentHashLength: 64,

    /* SettingValues.Hidden: SettingDto.Value of a secret-looking key. */
    hiddenSettingValue: '(hidden)',

    /* Runtime settings (src/IPAHub.Contracts/SettingsContracts.cs). GET page -> SettingsPageDto; PUT save
       SaveSettingRequest -> SettingDefinitionDto (400 "invalid_setting", 404 unknown key, 409 version conflict); POST reset
       ResetSettingRequest -> SettingDefinitionDto; POST restart RestartRequest -> 202. Reading needs AdminRead; saving,
       resetting and restarting are Owner only. ExpectedVersion 0 means "no stored row yet". */
    settings: Object.freeze({
      page: '/admin/settings',
      save: '/admin/settings',
      reset: '/admin/settings/reset',
      restart: '/admin/system/restart'
    }),
    /* SettingDefinitionDto.Type, .Source and .Applies. Every value is sent and received as a string. */
    settingTypes: Object.freeze(['int', 'long', 'double', 'bool', 'string', 'enum', 'duration-seconds']),
    settingSources: Object.freeze(['default', 'config', 'db']),
    settingApplies: Object.freeze(['live', 'restart']),
    settingSourceInfo: freezeMap({
      'default': { label: 'Default', help: 'The built-in default is in use.', kind: 'secondary' },
      config: { label: 'Configuration', help: 'Set by the configuration file or environment; not changed here.', kind: 'info' },
      db: { label: 'Changed here', help: 'Saved from this page; it overrides configuration and the default.', kind: 'success' }
    }),
    /* Poll while Sideload restarts: first check after restartPollFirstMs, then every restartPollMs, for at most restartPollMaxMs. */
    restartPollFirstMs: 3000,
    restartPollMs: 2000,
    restartPollMaxMs: 180000,

    /* AdminLimits. */
    reasonMaxLength: 1000,
    nameMaxLength: 200,
    pollOverrideMin: 5,
    pollOverrideMax: 1440,
    settingValueMax: 4000,
    sourceSettingsMaxBytes: 4096,
    /* Longest name, developer and assetPattern; longest subtitle. A description is bounded only by sourceSettingsMaxBytes. */
    sourceSettingsTextMax: 200,
    sourceSettingsSubtitleMax: 300,

    /* Auth routes (under apiBase). Request and response names are exactly those of AdminContracts.cs. */
    auth: Object.freeze({
      csrf: '/auth/csrf',
      login: '/auth/login',
      logout: '/auth/logout',
      me: '/auth/me',
      password: '/auth/password',
      mfaSetup: '/auth/mfa/setup',
      mfaEnable: '/auth/mfa/enable',
      mfaDisable: '/auth/mfa/disable'
    }),

    restoreRunbook: 'See docs/runbooks.md'
  });
})();
