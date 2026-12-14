// Edge /api/status ve bulut /api/exhibitions/{id}/summary yanıtlarının panelde kullanılan kısmı.

export type DecisionCount = { outcome: string; reason: string; count: number };

export type Passages = {
  verifiedEntries: number;
  estimatedEntries: number;
  verifiedExits: number;
  estimatedExits: number;
  uniqueTicketsEntered: number;
  insideVerified: number;
  insideEstimated: number;
  uncertain: number;
  pending: number;
  anonymousPassages: number;
};

export type EdgeStatus = {
  edgeId: string;
  exhibitionId: string;
  ready: boolean;
  notReadyReasons: string[];
  clockTrusted: boolean;
  storageHealthy: boolean;
  listVersion: number;
  ticketCount: number;
  kioskTicketCount: number;
  passages: Passages;
  decisions: DecisionCount[];
  outbox: { pending: number; acked: number; conflict: number; lastSeq: number };
  latency: { count: number; p50Ms: number; p95Ms: number; p99Ms: number; maxMs: number };
  recent: { at: string; laneId: string; outcome: string; reason: string; warnings: string[]; ticketRef: string | null }[];
  lanes: { laneId: string; gateGroup: string; direction: string; sensor: string; deadlineMs: number }[];
  generatedAt: string;
  devices: LaneDevice[] | null;
  deviceBroker: { enabled: boolean; running: boolean; port: number | null; tlsPort: number | null; connectedDevices: number; rejected: number; lastError: string | null } | null;
  cloudLive: { enabled: boolean; connected: boolean; notifications: number; lastNotificationAt: string | null; lastError: string | null } | null;
  authority: EdgeAuthority | null;
  backup: EdgeBackup | null;
  sync: {
    cloudConfigured: boolean;
    lastPullOk: string | null;
    lastPushOk: string | null;
    lastError: string | null;
    consecutiveFailures: number;
    authority: { holderEdgeId: string; epoch: number; verdict: string } | null;
  } | null;
};

export type LaneDevice = {
  laneId: string;
  lastContact: string | null;
  requests: number;
  authFailures: number;
  rateLimited: number;
  commandsDelivered: number;
  commandsNotApplied: number;
  commandsUnknown: number;
  commandsExpired: number;
  lastCommandError: string | null;
  online: boolean | null;
  onlineChangedAt: string | null;
  firmware: string | null;
};

export type CloudSummary = {
  exhibitionId: string;
  listVersion: number;
  tickets: number;
  kioskTickets: number;
  revokedTickets: number;
  verifiedEntries: number;
  estimatedEntries: number;
  verifiedExits: number;
  estimatedExits: number;
  uniqueTicketsEntered: number;
  insideVerified: number;
  insideEstimated: number;
  uncertain: number;
  pending: number;
  decisions: DecisionCount[];
  edges: { edgeId: string; epoch: number; contiguousSeq: number; maxSeq: number; received: number; lastSeen: string | null; lastEventAt: string | null }[];
  generatedAt: string;
};

// ---- Edge: yönetim yanıtları ----

export type EdgeAuthority = {
  epoch: number;
  fence: { holderEdgeId: string; holderEpoch: number; at: string; source: string } | null;
  takeoverFrom: string | null;
  takeoverAt: string | null;
  gapUnresolved: boolean;
};

export type EdgeBackup = {
  enabled: boolean; lastSuccessAt: string | null; lastFile: string | null; lastBytes: number | null;
  lastAttemptAt: string | null; lastError: string | null; consecutiveFailures: number; intervalMinutes: number;
};

export type ImportIssue = { line: number; severity: string; code: string; message: string };

export type EdgeImportResponse = {
  dataLines: number; valid: number; errorCount: number; warningCount: number; canActivate: boolean; issues: ImportIssue[];
  activation: { status: string; version: number; added: number; updated: number; unchanged: number; missingKept: number; error: string | null } | null;
};

export type SyncResult = {
  pullOk: boolean; pushOk: boolean; sent: number; accepted: number; duplicates: number; conflicts: number; error: string | null;
};

// ---- Bulut ----

export type Me = { userId: string | null; username: string; role: string; tenantId: string | null; kind: string };

export type Tenant = { tenantId: string; name: string; createdAt: string; disabled: boolean };

export type Exhibition = {
  exhibitionId: string; name: string; timeZone: string; days: string[]; reentryMode: string; pendingGrantTimeoutMs: number;
  listVersion: number; createdAt: string;
};

export type ImportResult = {
  applied: boolean; duplicateFile: boolean; version: number | null; dataLines: number; added: number; updated: number;
  unchanged: number; missing: number; revokedMissing: number; issues: ImportIssue[];
};

export type TicketListItem = {
  ticketId: string; externalRef: string | null; status: string; source: string; sourceRef: string | null;
  validDays: string[]; gateGroups: string[]; codeHint: string;
};

export type TicketPage = { total: number; items: TicketListItem[] };

export type ReviewItem = { id: number; kind: string; ref: string | null; detail: string; createdAt: string; resolvedAt: string | null; resolvedBy: string | null };

export type AuthorityView = {
  current: { exhibitionId: string; holderEdgeId: string; epoch: number; since: string; verdict: string } | null;
  history: { edgeId: string; epoch: number; since: string; source: string; actor: string; reason: string | null }[];
};

export type Distribution = {
  exhibitionId: string; publishedVersion: number; publishedAt: string | null; ticketCount: number; publishPendingSince: string | null;
  edges: { edgeId: string; appliedVersion: number; downloadedVersion: number; lastContact: string; ageSeconds: number; upToDate: boolean }[];
  generatedAt: string;
};

export type LaneReportRow = {
  day: string; laneId: string; direction: string; decisions: number; allowed: number; denied: number; review: number;
  uniqueTicketsAllowed: number; verifiedPassages: number; anonymousPassages: number; unmatchedPassages: number;
  denyReasons: Record<string, number>;
};

export type ExhibitionReport = {
  exhibitionId: string; name: string; timeZone: string; listVersion: number; lanes: LaneReportRow[];
  gaps: { edgeId: string; epoch: number; contiguousSeq: number; maxSeq: number }[];
  summary: CloudSummary; generatedAt: string;
};

export type User = {
  userId: string; tenantId: string | null; username: string; displayName: string; role: string; disabled: boolean;
  lockedUntil: string | null; createdAt: string;
};

export type EdgeDevice = {
  edgeId: string; tenantId: string; name: string; revoked: boolean; createdAt: string;
  certificates: { thumbprint: string; subject: string; notBefore: string; notAfter: string; revoked: boolean }[];
};

export type AuditEntry = { id: number; actor: string; action: string; target: string | null; detail: string | null; clientIp: string | null; at: string };

export type IntegrationClient = {
  clientId: string; tenantId: string; name: string; exhibitions: string[] | null; createdAt: string; createdBy: string | null;
  disabledAt: string | null; keys: { keyId: string; createdAt: string; lastUsedAt: string | null; revokedAt: string | null }[];
};

export type WebhookEndpoint = {
  endpointId: string; url: string; categories: string[]; exhibitions: string[] | null; secretVersion: number; enabled: boolean;
  createdAt: string; createdBy: string | null; deliveries: { pending: number; delivered: number; failed: number; dead: number };
};

export type WebhookDelivery = {
  deliveryId: string; endpointId: string; eventId: string; category: string; type: string; exhibitionId: string | null; status: string;
  attempts: number; nextAttemptAt: string; lastAttemptAt: string | null; lastStatusCode: number | null; lastError: string | null;
  createdAt: string; deliveredAt: string | null;
};

export type Alarm = {
  alarmId: number; kind: string; severity: "critical" | "warning"; exhibitionId: string | null; edgeId: string | null; laneId: string | null;
  message: string; firstSeen: string; lastSeen: string; clearedAt: string | null; acknowledgedAt: string | null;
  acknowledgedBy: string | null; note: string | null;
};

export type EdgeHealth = {
  edgeId: string; exhibitionId: string; receivedAt: string; ageSeconds: number;
  heartbeat: {
    version: string; ready: boolean; notReady: string[]; clockTrusted: boolean; storageHealthy: boolean; epoch: number; fenced: boolean;
    listVersion: number; outboxPending: number; oldestPendingAt: string | null; backupEnabled: boolean; lastBackupAt: string | null;
    diskFreeBytes: number | null; latencyP95Ms: number;
  };
};

export type SigningKey = {
  kid: string; issuer: string; status: string; signing: boolean; cloudHeld: boolean; gateGroups: string[]; days: string[];
  notBefore: string | null; notAfter: string | null; note: string | null; createdAt: string; createdBy: string | null;
  changedAt: string | null; changedBy: string | null; publicKey: string;
};

export type SignedCodeResult = {
  code: string; codeId: string; ticketId: string; kid: string; expiresAt: string; revokedPrevious: string[]; listVersion: number | null;
};

export type AutoCheck = { passed: boolean; detail: string };
export type CheckItemView = {
  key: string; phase: string; title: string; evidence: string; role: string; required: boolean; status: string;
  note: string | null; owner: string | null; updatedAt: string | null; updatedBy: string | null; auto: AutoCheck | null;
};
export type PhaseSummary = { total: number; ready: number; open: number; complete: boolean; autoFailing: number };
export type ChecklistView = { exhibitionId: string; items: CheckItemView[]; phases: Record<string, PhaseSummary> };
