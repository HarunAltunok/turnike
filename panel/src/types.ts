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
  lanes: { laneId: string; gateGroup: string; direction: string; sensor: string }[];
  generatedAt: string;
  sync: {
    cloudConfigured: boolean;
    lastPullOk: string | null;
    lastPushOk: string | null;
    lastError: string | null;
    consecutiveFailures: number;
  } | null;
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
