import { useEffect, useRef, useState } from 'react';
import type { LiveRun } from '../state';
import type { Citation, Tool } from '../types';
import { RunView } from './RunView';

const EXAMPLES = [
  'Why does my VPN keep disconnecting?',
  'Who is the owner of the password policy, and how long must a password be?',
  'My laptop is broken. How do I get a new one? Please open a ticket.',
  'Archive the tape backup document.',
];

interface Props {
  runs: LiveRun[]; tools: Tool[]; transport?: string; supervisor: boolean;
  onAsk: (question: string) => Promise<boolean>; onSource: (c: Citation) => void; onReview: () => void;
}

/** A conversation with the dynamic agent. */
export function Chat({ runs, tools, transport, supervisor, onAsk, onSource, onReview }: Props) {
  const [question, setQuestion] = useState('');
  const [busy, setBusy] = useState(false);
  const end = useRef<HTMLDivElement>(null);
  const last = runs.at(-1);
  // The braces matter: some browsers return a promise here, and React would treat it as a cleanup function.
  useEffect(() => { void end.current?.scrollIntoView({ block: 'end' }); }, [last?.draft, last?.steps.length, last?.status]);

  async function submit(text: string) {
    const trimmed = text.trim();
    if (!trimmed || busy) return;
    setBusy(true);
    setQuestion('');
    if (!(await onAsk(trimmed))) setQuestion(trimmed);
    setBusy(false);
  }

  return (
    <main className="with-tools">
      <aside className="panel tools">
        <h2>Tools</h2>
        <p className="muted small">Read from the MCP server{transport && ` over ${transport === 'Stdio' ? 'stdio' : 'HTTP'}`}.</p>
        <ul>
          {tools.map((t) => (
            <li key={t.name}><strong>{t.title}</strong>{t.needsApproval && <span className="badge">Needs approval</span>}<p className="muted small">{t.description}</p></li>
          ))}
        </ul>
      </aside>
      <section className="panel chat">
        <div className="messages" aria-live="polite">
          {runs.length === 0 && (
            <div className="empty">
              <h2>What do you need help with?</h2>
              {EXAMPLES.map((e) => <button key={e} className="example" onClick={() => void submit(e)}>{e}</button>)}
            </div>
          )}
          {runs.map((r) => <RunView key={r.id} run={r} showQuestion supervisor={supervisor} onSource={onSource} onReview={onReview} />)}
          <div ref={end} />
        </div>
        <form onSubmit={(e) => { e.preventDefault(); void submit(question); }}>
          <input aria-label="Your question" placeholder="Ask a question or request an action" value={question} maxLength={4000} onChange={(e) => setQuestion(e.target.value)} />
          <button className="primary" disabled={busy || !question.trim()}>{busy ? 'Working…' : 'Send'}</button>
        </form>
      </section>
    </main>
  );
}
