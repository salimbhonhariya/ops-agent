import { useEffect, useState, type FormEvent } from 'react';
import { getOverview, processNewClaims, setAutopilot, submitClaim } from '../api';
import type { NewClaim, Overview } from '../types';
import { CaseView } from './CaseView';

const daysAgo = (days: number) => new Date(Date.now() - days * 86_400_000).toISOString().slice(0, 10);
const SAMPLES: Record<string, NewClaim> = {
  'Small and clear': { policyNumber: 'P-100', type: 'Theft', lossDate: daysAgo(4), statement: 'My garden tools were stolen. The total value is $450.' },
  'Above the limit': { policyNumber: 'P-100', type: 'Fire', lossDate: daysAgo(6), statement: 'A fire damaged the kitchen. The repair costs $6400 in total.' },
  'Not covered': { policyNumber: 'P-200', type: 'Theft', lossDate: daysAgo(3), statement: 'My phone was stolen on holiday. The total value is $600.' },
};
const FIRST = SAMPLES['Small and clear']!;

interface Props { onError: (e: unknown) => void; onReview: () => void; refreshKey: number }

/** Governing the Conductor: set it going, see what it does, and handle the exceptions. */
export function ConductorPage({ onError, onReview, refreshKey }: Props) {
  const [data, setData] = useState<Overview>();
  const [claim, setClaim] = useState(FIRST);
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState('');

  useEffect(() => {
    getOverview().then(setData).catch(onError);
    const timer = setInterval(() => { getOverview().then(setData).catch(() => undefined); }, 2000);
    return () => clearInterval(timer);
  }, [onError, refreshKey]);

  async function act(work: () => Promise<string>) {
    setBusy(true);
    setNote('');
    try { setNote(await work()); setData(await getOverview()); } catch (e) { onError(e); }
    setBusy(false);
  }
  const submit = (e: FormEvent) => {
    e.preventDefault();
    void act(async () => `${(await submitClaim(claim)).claimId} was submitted.`);
  };

  if (!data) return <main><p className="muted">Loading…</p></main>;
  const cases = data.runs.flatMap((r) => r.cases);
  const count = (status: string) => cases.filter((c) => c.status === status).length;
  const on = data.autopilot.enabled;

  return (
    <main className="compare">
      <section className="panel">
        <div className="level-head">
          <div><h2>Conductor</h2><p className="small muted">Objective: take every insurance claim from intake to a correct outcome.</p></div>
          <div className="actions">
            <button disabled={busy} onClick={() => void act(async () => { const { started } = await processNewClaims(); return started ? `Started ${started} ${started === 1 ? 'claim' : 'claims'}.` : 'There are no new claims to start.'; })}>Process new claims now</button>
            <button className={on ? 'danger' : 'primary'} disabled={busy} aria-pressed={on} onClick={() => void act(async () => { await setAutopilot(!on); return on ? 'Autopilot is off. Claims in progress will still finish.' : 'Autopilot is on. New claims start by themselves.'; })}>{on ? 'Turn Autopilot off' : 'Turn Autopilot on'}</button>
          </div>
        </div>
        <p className="small" role="status">{note || (on ? `Autopilot is on${data.autopilot.changedBy ? `, set by ${data.autopilot.changedBy}` : ''}.` : 'Autopilot is off.')}</p>
        <p className="small muted">May pay by itself: up to ${data.limits.perClaim} per claim and ${data.limits.perDay} per day, when all four agents pass and the policy has at most {data.limits.maxRecentClaims} other claim in 12 months. Only a person can decline a claim.</p>
        <dl className="totals small">
          <div><dt>New, not started</dt><dd>{data.claims.filter((c) => c.status === 'New' && !cases.some((k) => k.claimId === c.claimId)).length}</dd></div>
          <div><dt>Settled</dt><dd>{count('Settled')}</dd></div>
          <div><dt>Need a person</dt><dd>{count('Escalated')}{count('Escalated') > 0 && <button className="review" onClick={onReview}>Review</button>}</dd></div>
        </dl>
      </section>
      <div className="conductor-columns">
        <section className="panel">
          <h2>Submit a claim</h2>
          <div className="examples">{Object.entries(SAMPLES).map(([name, sample]) => <button key={name} className="chip" onClick={() => setClaim(sample)}>{name}</button>)}</div>
          <form className="claim-form" onSubmit={submit}>
            <label>Policy<select value={claim.policyNumber} onChange={(e) => setClaim({ ...claim, policyNumber: e.target.value })}>{['P-100', 'P-200', 'P-300', 'P-400'].map((p) => <option key={p}>{p}</option>)}</select></label>
            <label>Type<select value={claim.type} onChange={(e) => setClaim({ ...claim, type: e.target.value })}>{['Theft', 'Fire', 'WaterDamage', 'LostLuggage', 'TripCancellation', 'Collision'].map((t) => <option key={t}>{t}</option>)}</select></label>
            <label>Date of loss<input type="date" required value={claim.lossDate} max={daysAgo(0)} onChange={(e) => setClaim({ ...claim, lossDate: e.target.value })} /></label>
            <label>What happened<textarea required rows={3} maxLength={4000} value={claim.statement} onChange={(e) => setClaim({ ...claim, statement: e.target.value })} /></label>
            <button className="primary" disabled={busy}>Submit claim</button>
          </form>
        </section>
        <section>
          {cases.length === 0 && <p className="panel muted">Nothing processed yet. Turn Autopilot on, or select Process new claims now.</p>}
          <div className="cases">
            {data.runs.filter((r) => r.cases.length > 0).map((r) => (
              <article key={r.id} className="panel">
                {r.cases.map((c) => <CaseView key={c.claimId} item={c} />)}
                <p className="small">{r.cases.map((c) => c.outcome).filter(Boolean).join(' ') || r.error}</p>
                <p className="small muted">Started by {r.requestedBy} · {r.modelCalls} model calls</p>
              </article>
            ))}
          </div>
        </section>
      </div>
    </main>
  );
}
