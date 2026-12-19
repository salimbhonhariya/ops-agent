import { readSse } from './sse';
import type { AppConfig, Claim, Level, NewClaim, Overview, Run, Tool } from './types';

// The API requires this header on changes, which stops other websites sending requests as the user.
const HEADERS = { 'X-OpsAgent-Request': '1', 'Content-Type': 'application/json' };

export class ApiError extends Error {
  constructor(readonly status: number, message: string) { super(message); }
}

async function send(path: string, body?: unknown): Promise<Response> {
  const init: RequestInit = body === undefined ? { headers: HEADERS } : { method: 'POST', headers: HEADERS, body: JSON.stringify(body) };
  const response = await fetch(path, init).catch(() => {
    // An expired sign-in also ends up here: the redirect to the login page is blocked for API calls.
    throw new ApiError(0, "Couldn't reach the server. If you've been away for a while, reload the page to sign in again.");
  });
  if (response.ok) return response;
  if (response.status === 401) throw new ApiError(401, 'Your session has ended. Reload the page to sign in again.');
  if (response.status === 429) throw new ApiError(429, 'Too many requests. Wait a minute and try again.');
  const problem = (await response.json().catch(() => ({}))) as { detail?: string };
  throw new ApiError(response.status, problem.detail ?? `Request failed (${response.status}).`);
}

const get = async <T>(path: string) => (await (await send(path)).json()) as T;

export const getConfig = () => get<AppConfig>('/api/config');
export const getTools = () => get<Tool[]>('/api/tools');
export const getRun = (id: string) => get<Run>(`/api/runs/${id}`);
export const getApprovals = () => get<Run[]>('/api/approvals');
export const getClaims = async () => (await get<{ claims: Claim[] }>('/api/claims')).claims;
export const getOverview = () => get<Overview>('/api/conductor');
export const setAutopilot = (enabled: boolean) => send('/api/conductor/autopilot', { enabled });
export const processNewClaims = async () => (await (await send('/api/conductor/process', {})).json()) as { started: number };
export const submitClaim = async (claim: NewClaim) => (await (await send('/api/conductor/claims', claim)).json()) as { claimId: string };

export type OnEvent = (event: string, data: unknown) => void;

async function stream(response: Response, onEvent: OnEvent): Promise<void> {
  let finished = false;
  for await (const { event, data } of readSse(response.body!)) {
    if (event === 'done') finished = true;
    onEvent(event, JSON.parse(data));
  }
  if (!finished) throw new ApiError(0, 'The connection closed early. The work continues on the server. Reload the page to see it.');
}

export const ask = async (question: string, level: Level, previousRunId: string | undefined, onEvent: OnEvent) =>
  stream(await send('/api/runs', { question, level, previousRunId }), onEvent);

/** While other actions in the run still wait, the server answers with the run instead of a stream. */
export async function decide(runId: string, callId: string, approve: boolean, reason: string, onEvent: OnEvent): Promise<void> {
  const response = await send(`/api/runs/${runId}/decisions`, { callId, approve, reason });
  if (response.headers.get('Content-Type')?.startsWith('text/event-stream')) await stream(response, onEvent);
  else onEvent('done', await response.json());
}
