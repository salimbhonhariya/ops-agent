export interface AppConfig { user: string; isSupervisor: boolean; demoMode: boolean; transport: string; allowSelfApproval: boolean }
export interface Tool { name: string; title: string; description: string; needsApproval: boolean }
export interface Citation { number: number; documentId: string; title: string; section: string; text: string; version: string }
export type StepStatus = 'Running' | 'Done' | 'Failed' | 'AwaitingApproval' | 'Rejected';
export interface Step {
  callId: string; tool: string; title: string; arguments: Record<string, unknown>; needsApproval: boolean;
  status: StepStatus; result?: string; decidedBy?: string; reason?: string; approved?: boolean;
}
export type RunStatus = 'Running' | 'AwaitingApproval' | 'Completed' | 'Failed';
export interface Run {
  id: string; question: string; requestedBy: string; createdAt: string; status: RunStatus;
  steps: Step[]; plans: string[]; citations: Citation[]; answer?: string; grounded: boolean; error?: string;
}
