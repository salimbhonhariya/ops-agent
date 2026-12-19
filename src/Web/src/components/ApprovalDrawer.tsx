import { useState } from 'react';
import { isWaiting } from '../state';
import type { Run, Step } from '../types';
import { Arguments } from './Arguments';

type Decide = (run: Run, callId: string, approve: boolean, reason: string) => Promise<void>;

export function ApprovalDrawer({ runs, onDecide, onClose }: { runs: Run[]; onDecide: Decide; onClose: () => void }) {
  const waiting = runs.flatMap((run) => run.steps.filter(isWaiting).map((step) => ({ run, step })));
  return (
    <aside className="drawer" role="dialog" aria-label="Approvals">
      <div className="drawer-head"><h2>Waiting for approval</h2><button onClick={onClose}>Close</button></div>
      {waiting.length === 0 && <p className="muted">Nothing is waiting.</p>}
      {waiting.map(({ run, step }) => <Request key={step.callId} run={run} step={step} onDecide={onDecide} />)}
    </aside>
  );
}

function Request({ run, step, onDecide }: { run: Run; step: Step; onDecide: Decide }) {
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const conductor = run.level === 'Conductor';
  const decide = async (approve: boolean) => {
    setBusy(true);
    await onDecide(run, step.callId, approve, reason);
    setBusy(false);
  };
  return (
    <section className="request">
      <h3>{step.title}</h3>
      <p className="small muted">{conductor ? `The Conductor recommends this. Started by ${run.requestedBy}.` : `${run.requestedBy} asked: “${run.question}”`}</p>
      <Arguments values={step.arguments} />
      <label className="small">Reason (optional)<input value={reason} maxLength={500} onChange={(e) => setReason(e.target.value)} /></label>
      <div className="actions">
        <button className="primary" disabled={busy} onClick={() => void decide(true)}>{conductor ? 'Agree and continue' : 'Approve'}</button>
        <button className="danger" disabled={busy} onClick={() => void decide(false)}>{conductor ? "I'll take over" : 'Decline'}</button>
      </div>
    </section>
  );
}
