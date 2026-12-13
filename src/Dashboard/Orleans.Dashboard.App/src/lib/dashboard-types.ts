// JSON models shared by the dashboard views and their tables.
export interface SimpleGrainStat {
  grainType: string;
  siloAddress: string;
  activationCount: number;
  totalSeconds: number;
  totalAwaitTime: number;
  totalCalls: number;
  totalExceptions: number;
}

export interface DashboardCounters {
  simpleGrainStats: SimpleGrainStat[];
  totalActiveHostCount: number;
  totalActiveHostCountHistory: number[];
  totalActivationCountHistory: number[];
  hosts: {
    siloAddress: string;
    status: string;
    siloName: string;
    hostName: string | null;
    startTime?: string | null;
    updateZone: number;
    faultZone: number;
    roleName?: string | null;
    proxyPort?: number;
  }[];
}
