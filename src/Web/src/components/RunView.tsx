import { isWaiting, splitCitations, type LiveRun } from '../state';
import type { Citation, Step } from '../types';
import { Arguments } from './Arguments';
import { CaseView } from './CaseView';

const STATUS: Record<Step['status'], string> = { Running: 'Running', Done: 'Done', Failed: 'Failed', AwaitingApproval: 'Waiting for approval', Rejected: 'Declined' };

interface Props { run: LiveRun; showQuestion?: boolean; supervisor: boolean; onSource: (c: Citation) => void; onReview: () => void }

export function RunView({ run, showQuestion, supervisor, onSource, onReview }: Props) {
  const text = run.answer ?? run.draft;
  return (
    <article className="run">
      {showQuestion && <p className="question">{run.question}</p>}
      {run.cases.map((c) => <CaseView key={c.claimId} item={c} />)}
      {run.level !== 'Conductor' && (run.steps.length > 0 || run.plans.length > 0) && (
        <details className="trace" open={run.status !== 'Completed'}>
          <summary>{run.steps.length} {run.steps.length === 1 ? 'step' : 'steps'}</summary>
          {run.plans.length > 0 && <ol className="plans">{run.plans.map((p, i) => <li key={i}>{p}</li>)}</ol>}
          {run.steps.map((s) => (
            <details key={s.callId} className={`step ${s.status.toLowerCase()}`}>
              <summary><span>{s.title}</span> <code>{s.tool}</code> <span className="status">{STATUS[s.status]}{s.decidedBy && ` · ${s.decidedBy}`}</span></summary>
              <Arguments values={s.arguments} />
              {s.result && <pre>{format(s.result)}</pre>}
            </details>
          ))}
        </details>
      )}
      {run.steps.some(isWaiting) && (
        <div className="banner warn">
          <span>{run.level === 'Conductor' ? "This is outside the Conductor's limits, so a person has to decide." : "This needs a supervisor's approval. Nothing has been changed yet."}</span>
          {supervisor && <button onClick={onReview}>Review</button>}
        </div>
      )}
      {text && (
        <p className="answer">
          {splitCitations(text, run.citations).map((part, i) => typeof part === 'string' ? part
            : <button key={i} className="cite" title={`${part.title}: ${part.section}`} aria-label={`Source ${part.number}: ${part.title}`} onClick={() => onSource(part)}>{part.number}</button>)}
        </p>
      )}
      {run.status === 'Completed' && run.level !== 'Conductor' && !run.grounded && <p className="muted small">This answer doesn't cite a document.</p>}
      {run.status === 'Running' && !text && <p className="muted">Working…</p>}
      {run.error && <div className="banner error">{run.error}</div>}
    </article>
  );
}

function format(json: string): string {
  try { return JSON.stringify(JSON.parse(json), null, 2); } catch { return json; }
}
