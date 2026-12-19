import { useEffect, useState } from 'react';
import { getClaims } from '../api';
import { changesMade, toolCalls, type LiveRun } from '../state';
import type { Citation, Claim, Level } from '../types';
import { RunView } from './RunView';

const LEVELS: { level: Level; name: string; summary: string; facts: [string, string][] }[] = [
  {
    level: 'Deterministic', name: 'Deterministic AI', summary: 'Follows fixed rules. The same words always give the same answer.',
    facts: [['Picks the steps', 'Fixed rules'], ['Writes the answer', 'A template'], ['Makes changes', 'No'], ['People', 'Configure the rules']],
  },
  {
    level: 'Copilot', name: 'Assistive Copilot', summary: 'Looks things up and writes a suggestion. You do the work.',
    facts: [['Picks the steps', 'One fixed search'], ['Writes the answer', 'AI model'], ['Makes changes', 'No, drafts only'], ['People', 'Direct every step']],
  },
  {
    level: 'Agent', name: 'Dynamic Agentic AI', summary: 'Plans its own steps, picks its tools and can act.',
    facts: [['Picks the steps', 'AI model'], ['Writes the answer', 'AI model'], ['Makes changes', 'Yes, each one approved'], ['People', 'Supervise']],
  },
  {
    level: 'Conductor', name: 'Conductor AI', summary: 'Directs a team of specialist agents. Acts by itself within limits.',
    facts: [['Picks the steps', 'AI, for four agents'], ['Writes the answer', 'AI model'], ['Makes changes', 'Yes, within limits'], ['People', 'Handle exceptions']],
  },
];
const OTHER = 'My laptop is broken. How do I get a new one? Please open a ticket.';

interface Props {
  runs: LiveRun[]; demoMode: boolean; supervisor: boolean;
  onRun: (question: string, levels: Level[]) => Promise<void>; onSource: (c: Citation) => void; onReview: () => void;
}

/** The same question, handled in four ways, side by side. */
export function Compare({ runs, demoMode, supervisor, onRun, onSource, onReview }: Props) {
  const [question, setQuestion] = useState('Process claim CLM-1001');
  const [claims, setClaims] = useState<Claim[]>([]);
  const text = question.trim();
  const levels = LEVELS.map((l) => l.level).filter((l) => l !== 'Conductor' || supervisor);
  const isRunning = (level: Level) => runs.some((r) => r.level === level && r.status === 'Running');
  const anyRunning = levels.some(isRunning);

  // Claims change while they are processed, so offer the ones that are still new.
  useEffect(() => { if (!anyRunning) getClaims().then(setClaims).catch(() => undefined); }, [anyRunning]);
  const examples = [...claims.filter((c) => c.status === 'New').slice(0, 4).map((c) => `Process claim ${c.claimId}`), OTHER];

  return (
    <main className="compare">
      <section className="panel">
        <form onSubmit={(e) => { e.preventDefault(); if (text && !anyRunning) void onRun(text, levels); }}>
          <input aria-label="Question for all types" value={question} maxLength={4000} onChange={(e) => setQuestion(e.target.value)} />
          <button className="primary" disabled={!text || anyRunning}>{anyRunning ? 'Working…' : 'Run all'}</button>
        </form>
        <div className="examples">
          <span className="muted small">Try:</span>
          {examples.map((e) => <button key={e} className="chip" onClick={() => setQuestion(e)}>{e}</button>)}
        </div>
        {demoMode && <p className="muted small">Demo mode: simple rules stand in for the AI model in types 2, 3 and 4. You see how each type works, but not real AI answers.</p>}
      </section>
      <div className="columns">
        {LEVELS.map(({ level, name, summary, facts }, i) => {
          const run = runs.find((r) => r.level === level);
          return (
            <section key={level} className="panel level" aria-label={name}>
              <div className="level-head">
                <h2>{i + 1}. {name}</h2>
                <button disabled={!text || isRunning(level) || !levels.includes(level)} onClick={() => void onRun(text, [level])} aria-label={`Run ${name}`}>Run</button>
              </div>
              <p className="small">{summary}</p>
              <dl className="small">{facts.map(([k, v]) => <div key={k}><dt>{k}</dt><dd>{v}</dd></div>)}</dl>
              <div className="result" aria-live="polite">
                {run ? (
                  <>
                    {run.question !== text && <p className="muted small">Question: {run.question}</p>}
                    <RunView run={run} supervisor={supervisor} onSource={onSource} onReview={onReview} />
                    {run.status !== 'Running' && <Totals run={run} />}
                  </>
                ) : <p className="muted">{levels.includes(level) ? 'Not run yet.' : 'Only supervisors can run the Conductor.'}</p>}
              </div>
            </section>
          );
        })}
      </div>
    </main>
  );
}

function Totals({ run }: { run: LiveRun }) {
  return (
    <dl className="totals small">
      <div><dt>Tool calls</dt><dd>{toolCalls(run)}</dd></div>
      <div><dt>Model calls</dt><dd>{run.modelCalls}</dd></div>
      <div><dt>Changes made</dt><dd>{changesMade(run)}</dd></div>
    </dl>
  );
}
