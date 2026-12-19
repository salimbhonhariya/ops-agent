import { describe, expect, it } from 'vitest';
import { readSse } from './sse';
import { applyEvent, changesMade, isWaiting, splitCitations, type LiveRun } from './state';
import type { Citation, Step } from './types';

const run: LiveRun = { id: '1', level: 'Agent', question: 'q', requestedBy: 'a', createdAt: '', status: 'Running', steps: [], plans: [], citations: [], cases: [], grounded: false, modelCalls: 0, draft: '' };
const step: Step = { callId: 'c1', tool: 'create_ticket', title: 'Create a ticket', arguments: {}, needsApproval: true, autonomous: false, status: 'AwaitingApproval' };
const source: Citation = { number: 2, documentId: 'd', title: 'T', section: 'S', text: 'x', version: '1' };

describe('applyEvent', () => {
  it('moves text into the plan when tool calls follow it', () => {
    let next = applyEvent(applyEvent(run, 'delta', { text: "I'll " }), 'delta', { text: 'search.' });
    expect(next.draft).toBe("I'll search.");
    next = applyEvent(next, 'plan', { text: "I'll search." });
    expect([next.draft, next.plans]).toEqual(['', ["I'll search."]]);
  });

  it('updates a step instead of adding it twice', () => {
    const next = applyEvent(applyEvent(run, 'step', step), 'step', { ...step, status: 'Done' });
    expect(next.steps.map((s) => s.status)).toEqual(['Done']);
  });
});

it('stops asking once a decision is recorded', () => {
  expect(isWaiting(step)).toBe(true);
  expect(isWaiting({ ...step, approved: true })).toBe(false);
});

it('turns only real citation numbers into buttons', () => {
  expect(splitCitations('Yes [2]. No [9].', [source])).toEqual(['Yes ', source, '. No ', '[9]', '.']);
});

it('reads events split across network chunks', async () => {
  const bytes = new TextEncoder().encode('event: delta\ndata: {"text":"é"}\r\n\r\nevent: done\ndata: {}\n\n');
  const body = new ReadableStream<Uint8Array>({ start(c) { for (const b of bytes) c.enqueue(Uint8Array.of(b)); c.close(); } });
  const events = [];
  for await (const e of readSse(body)) events.push(e);
  expect(events).toEqual([{ event: 'delta', data: '{"text":"é"}' }, { event: 'done', data: '{}' }]);
});

it('counts only changes that really happened', () => {
  const steps: Step[] = [
    { ...step, callId: 'a', status: 'Done', approved: true }, // approved by a person
    { ...step, callId: 'b', status: 'Done', needsApproval: false, autonomous: true }, // by the Conductor
    { ...step, callId: 'c', status: 'Rejected' }, step,
    { ...step, callId: 'd', status: 'Done', needsApproval: false }, // a lookup
  ];
  expect(changesMade({ ...run, steps })).toBe(2);
});
