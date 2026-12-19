import type { ClaimCase, CaseTask } from '../types';

const CASE: Record<ClaimCase['status'], string> = { Running: 'In progress', Escalated: 'Needs a person', Settled: 'Settled', HandedOver: 'With a person', Failed: 'Stopped' };
const label = (t: CaseTask) => (t.status === 'Done' ? (t.verdict === 'Pass' ? 'Passed' : 'Concern') : t.status);

/** One claim: what each specialist agent found, and everything the Conductor did. */
export function CaseView({ item }: { item: ClaimCase }) {
  return (
    <section className="case" aria-label={`Claim ${item.claimId}`}>
      <div className="level-head"><strong>{item.claimId}</strong><span className={`badge ${item.status.toLowerCase()}`}>{CASE[item.status]}</span></div>
      <ul className="agents">
        {item.tasks.map((t) => (
          <li key={t.id}>
            <span>{t.agent}</span>
            <span className={`state ${label(t).toLowerCase()}`}>{label(t)}{t.attempts > 1 && ` · try ${t.attempts}`}</span>
            <p className="muted">{t.summary ?? t.goal}</p>
          </li>
        ))}
      </ul>
      {item.events.length > 0 && (
        <details><summary className="muted">History ({item.events.length})</summary>
          <ol className="history">{item.events.map((e, i) => <li key={i}><span className="muted">{new Date(e.at).toLocaleTimeString()}</span> <strong>{e.who}</strong> {e.text}</li>)}</ol>
        </details>
      )}
    </section>
  );
}
