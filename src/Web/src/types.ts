export interface AppConfig { user: string; isSupervisor: boolean; demoMode: boolean; transport: string; allowSelfApproval: boolean }
export interface Tool { name: string; title: string; description: string; needsApproval: boolean }
export interface Citation { number: number; documentId: string; title: string; section: string; text: string; version: string }
export type StepStatus = 'Running' | 'Done' | 'Failed' | 'AwaitingApproval' | 'Rejected';
export interface Step {
  callId: string; tool: string; title: string; arguments: Record<string, unknown>; needsApproval: boolean; autonomous: boolean;
  status: StepStatus; result?: string; decidedBy?: string; reason?: string; approved?: boolean;
}
export type RunStatus = 'Running' | 'AwaitingApproval' | 'Completed' | 'Failed';
export type Level = 'Deterministic' | 'Copilot' | 'Agent' | 'Conductor';
export interface Run {
  id: string; level: Level; question: string; requestedBy: string; createdAt: string; status: RunStatus;
  steps: Step[]; plans: string[]; citations: Citation[]; cases: ClaimCase[]; answer?: string; grounded: boolean; modelCalls: number; error?: string;
}

export interface CaseTask {
  id: string; agent: string; goal: string; dependsOn: string[]; status: 'Planned' | 'Running' | 'Done' | 'Failed';
  attempts: number; verdict?: 'Pass' | 'Concern'; summary?: string; tools: { tool: string; ok: boolean }[];
}
export interface ClaimCase {
  claimId: string; status: 'Running' | 'Escalated' | 'Settled' | 'HandedOver' | 'Failed'; tasks: CaseTask[];
  events: { at: string; who: string; text: string }[]; plans: number; outcome?: string;
}
export interface Claim { claimId: string; policyNumber: string; type: string; lossDate: string; reportedDate: string; status: 'New' | 'Approved' | 'Declined'; paidAmount?: number }
export interface Limits { perClaim: number; perDay: number; maxRecentClaims: number }
export interface Overview { autopilot: { enabled: boolean; changedBy?: string }; limits: Limits; claims: Claim[]; runs: Run[] }
export interface NewClaim { policyNumber: string; type: string; lossDate: string; statement: string }
