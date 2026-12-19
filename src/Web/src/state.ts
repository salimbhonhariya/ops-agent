import type { Citation, ClaimCase, Level, Run, Step } from './types';

/** A run as shown on screen. `draft` is text that is still arriving. */
export interface LiveRun extends Run { draft: string }

export const newRun = (question: string, level: Level): LiveRun => ({
  id: crypto.randomUUID(), level, question, requestedBy: '', createdAt: '', status: 'Running',
  steps: [], plans: [], citations: [], cases: [], grounded: false, modelCalls: 0, draft: '',
});

export const isWaiting = (step: Step) => step.status === 'AwaitingApproval' && step.approved === undefined;

/** Applies one event from the server to a run. */
export function applyEvent(run: LiveRun, event: string, data: unknown): LiveRun {
  switch (event) {
    case 'run':
    case 'done': return { ...(data as Run), draft: '' };
    case 'delta': return { ...run, draft: run.draft + (data as { text: string }).text };
    case 'plan': {
      // The text turned out to be a plan for the next step, not the answer.
      const { text } = data as { text: string };
      return { ...run, draft: '', plans: text ? [...run.plans, text] : run.plans };
    }
    case 'step': {
      const step = data as Step;
      const known = run.steps.some((s) => s.callId === step.callId);
      return { ...run, steps: known ? run.steps.map((s) => (s.callId === step.callId ? step : s)) : [...run.steps, step] };
    }
    case 'citations': return { ...run, citations: data as Citation[] };
    case 'cases': return { ...run, cases: data as ClaimCase[] };
    default: return run;
  }
}

/** Splits an answer into text and citation numbers, so numbers can become buttons. */
export function splitCitations(text: string, citations: Citation[]): (string | Citation)[] {
  return text.split(/(\[\d+\])/).filter(Boolean).map((part) => {
    const number = /^\[(\d+)\]$/.exec(part)?.[1];
    return citations.find((c) => String(c.number) === number) ?? part;
  });
}

/** Follows one run while events arrive, and publishes every new version. */
export function trackRun(start: LiveRun, publish: (previousId: string, run: LiveRun) => void) {
  let live = start;
  return {
    get current() { return live; },
    apply(event: string, data: unknown) {
      const previousId = live.id;
      live = applyEvent(live, event, data);
      publish(previousId, live);
    },
  };
}

export const changesMade = (run: Run) => run.steps.filter((s) => (s.needsApproval || s.autonomous) && s.status === 'Done').length;

export const toolCalls = (run: Run) => run.steps.filter((s) => s.status === 'Done' || s.status === 'Failed').length
  + run.cases.flatMap((c) => c.tasks).reduce((sum, t) => sum + t.tools.length, 0);
