/* IPAHub admin: the API contract as the admin UI uses it (docs/api-contract.md, src/IPAHub.Contracts/AdminContracts.cs,
   src/IPAHub.Domain/Enums.cs, src/IPAHub.Host/Shared/Policies.cs). Everything the UI assumes about the server lives here.
   Values marked "NOT FIXED BY THE CONTRACT" are the UI's best reading of a gap in the contract; change them here only. */
(function () {
  'use strict';

  function freezeAll(list) { return Object.freeze(list.map(function (x) { return Object.freeze(x); })); }

  var roles = Object.freeze(['Owner', 'Operator', 'Moderator', 'Auditor']);

  window.IHContract = Object.freeze({
    apiBase: '/api/v1',
    csrfHeader: 'X-CSRF-Token',
    correlationHeader: 'X-Correlation-Id',
    reasonMinLength: 3,
    pageLimit: 50,

    roles: roles,
    roleHelp: Object.freeze({
      Owner: 'Everything, including users, API keys, settings and backups.',
      Operator: 'Sources, discovery, jobs, publications, incidents and moderation.',
      Moderator: 'Catalog moderation and reports.',
      Auditor: 'Read-only access to every admin view.'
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
      { id: 'publications', href: '/admin/publications.html', label: 'Publications', icon: 'Package', policy: 'read' },
      { id: 'jobs', href: '/admin/jobs.html', label: 'Jobs', icon: 'ListChecks', policy: 'read' },
      { id: 'notifications', href: '/admin/notifications.html', label: 'Notifications', icon: 'Bell', policy: 'read' },
      { id: 'incidents', href: '/admin/incidents.html', label: 'Incidents', icon: 'Siren', policy: 'read' },
      { id: 'audit', href: '/admin/audit.html', label: 'Audit log', icon: 'ScrollText', policy: 'read' },
      { id: 'backups', href: '/admin/backups.html', label: 'Backups', icon: 'HardDrive', policy: 'read' },
      { id: 'settings', href: '/admin/settings.html', label: 'Settings', icon: 'Settings', policy: 'read' },
      { id: 'users', href: '/admin/users.html', label: 'Users and API keys', icon: 'Users', policy: 'owner' },
      { id: 'mfa', href: '/admin/mfa.html', label: 'Two-factor sign-in', icon: 'ShieldCheck', policy: 'signedIn' }
    ]),

    /* Domain enums (stored and serialized by name). */
    sourceStatuses: Object.freeze(['Discovered', 'Validating', 'PendingApproval', 'Active', 'Degraded', 'Offline', 'Disabled', 'Quarantined', 'Retired']),
    trustStates: Object.freeze(['Unreviewed', 'PublisherVerified', 'CommunityReviewed', 'Quarantined', 'Blocked']),
    rightsStates: Object.freeze(['Unknown', 'Permitted', 'Restricted', 'Revoked']),
    sourceFormats: Object.freeze(['Unknown', 'AltStore', 'ESign', 'Scarlet', 'GitHubReleases']),
    modifications: Object.freeze(['Unknown', 'Original', 'OpenSource', 'Modified']),
    provenanceStates: Object.freeze(['Unverified', 'PublisherClaimed', 'Verified', 'Conflicting']),
    categories: Object.freeze(['Unknown', 'Games', 'Apps', 'Emulators', 'Utilities', 'DeveloperTools']),
    linkStates: Object.freeze(['Unknown', 'Available', 'Unavailable', 'Expired', 'Blocked']),
    jobStates: Object.freeze(['Pending', 'Leased', 'Succeeded', 'Failed', 'Cancelled', 'Dead']),
    jobTypes: Object.freeze(['FetchSource', 'Discovery', 'Publish', 'MirrorPublish', 'DownloadCheck', 'Retention', 'NotificationDelivery', 'QualityScore']),
    candidateStates: Object.freeze(['Discovered', 'Validating', 'PendingReview', 'Approved', 'Rejected', 'Duplicate']),
    candidateFinalStates: Object.freeze(['Approved', 'Rejected', 'Duplicate']),
    publicationStates: Object.freeze(['Building', 'Validated', 'Current', 'Superseded', 'Failed', 'RolledBack']),

    /* Source statuses an administrator sets that stop polling or publication; changing to them needs confirmation. */
    destructiveSourceStatuses: Object.freeze(['Disabled', 'Quarantined', 'Retired']),

    /* POST /admin/sources/bulk actions. */
    bulkActions: freezeAll([
      { value: 'enable', label: 'Enable', effect: 'Enabled sources return to normal polling and can be published again if their rights allow it.' },
      { value: 'disable', label: 'Disable', effect: 'Disabled sources stop polling. Their listings stop being published at the next publication.' },
      { value: 'quarantine', label: 'Quarantine', effect: 'Quarantined sources stop being published until an administrator reviews them again.', destructive: true },
      { value: 'retire', label: 'Retire', effect: 'Retired sources stop polling permanently and their listings leave the catalog at the next publication.', destructive: true },
      { value: 'refresh', label: 'Refresh now', effect: 'A fetch job is queued for each affected source.' }
    ]),

    /* ModerationRequest.Action. */
    moderationActions: freezeAll([
      { value: 'exclude', label: 'Exclude', effect: 'The target stops being published at the next publication. Nothing is deleted.', destructive: true },
      { value: 'include', label: 'Include', effect: 'A previous exclusion is lifted; the target is published again if every other rule allows it.' },
      { value: 'takedown', label: 'Take down', effect: 'Emergency removal: the target is removed from every export and cannot come back through a rollback until it is restored.', destructive: true },
      { value: 'restore', label: 'Restore', effect: 'A previous takedown is lifted; the target is published again if every other rule allows it.' }
    ]),

    /* NOT FIXED BY THE CONTRACT: ModerationRequest.TargetType strings ("a version-source observation, a variant, an
       application or a source"). The UI sends these names; the admin API must accept them. */
    moderationTargetTypes: freezeAll([
      { value: 'Application', label: 'Application' },
      { value: 'Variant', label: 'Variant' },
      { value: 'VersionSource', label: 'Version listing from one source' },
      { value: 'Source', label: 'Source' }
    ]),

    /* NOT FIXED BY THE CONTRACT: ResolveReportRequest.State values. Reports start as "Open" (0001_initial.sql). */
    reportResolutionStates: freezeAll([
      { value: 'Resolved', label: 'Resolved (action taken or correction made)' },
      { value: 'Dismissed', label: 'Dismissed (no action needed)' }
    ]),
    reportOpenState: 'Open',

    /* NOT FIXED BY THE CONTRACT: API key scope names. Scopes are entered as free text; these are suggestions only. */
    apiKeyScopeSuggestions: Object.freeze(['admin', 'quota.high']),

    /* NOT FIXED BY THE CONTRACT: MFA request/response shapes. The UI reads the setup response tolerantly and sends the
       code under both names below (System.Text.Json ignores unknown properties). */
    mfa: Object.freeze({
      setup: '/auth/mfa/setup',
      enable: '/auth/mfa/enable',
      disable: '/auth/mfa/disable',
      codeFields: Object.freeze(['code', 'totpCode']),
      uriFields: Object.freeze(['otpauthUri', 'otpAuthUri', 'authenticatorUri', 'uri']),
      secretFields: Object.freeze(['secret', 'sharedKey', 'key'])
    }),

    incidentOpenState: 'Open',
    restoreRunbook: 'See docs/runbooks.md'
  });
})();
