import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react';
import { ask, decide, getApprovals, getConfig, getRun, getTools } from './api';
import { ApprovalDrawer } from './components/ApprovalDrawer';
import { RunView } from './components/RunView';
import { applyEvent, isWaiting, trackRun, type LiveRun } from './state';
import type { AppConfig, Citation, Run, Tool } from './types';

const EXAMPLES = [
  'Why does my VPN keep disconnecting?',
  'Who is the owner of the password policy, and how long must a password be?',
  'My laptop is broken. How do I get a new one? Please open a ticket.',
  'Archive the tape backup document.',
];

const message = (e: unknown) => (e instanceof Error ? e.message : 'Something went wrong.');

export function App() {
  const [config, setConfig] = useState<AppConfig>();
  const [tools, setTools] = useState<Tool[]>([]);
  const [runs, setRuns] = useState<LiveRun[]>([]);
  const [approvals, setApprovals] = useState<Run[]>([]);
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [source, setSource] = useState<Citation>();
  const [question, setQuestion] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const end = useRef<HTMLDivElement>(null);

  useEffect(() => {
    getConfig().then(setConfig).catch((e: unknown) => setError(message(e)));
    getTools().then(setTools).catch((e: unknown) => setError(message(e)));
  }, []);

  const supervisor = config?.isSupervisor ?? false;
  const refreshApprovals = useCallback(async () => {
    if (supervisor) setApprovals(await getApprovals());
  }, [supervisor]);

  // Supervisors see requests from other people. People who asked see the result of a decision made elsewhere.
  const waitingIds = runs.filter((r) => r.status === 'AwaitingApproval').map((r) => r.id).join();
  useEffect(() => {
    const poll = () => {
      refreshApprovals().catch(() => undefined);
      for (const id of waitingIds.split(',').filter(Boolean))
        getRun(id).then((run) => setRuns((all) => all.map((r) => (r.id === id && run.status !== 'AwaitingApproval' ? { ...run, draft: '' } : r)))).catch(() => undefined);
    };
    poll();
    const timer = setInterval(poll, 5000);
    return () => clearInterval(timer);
  }, [refreshApprovals, waitingIds]);

  const last = runs.at(-1);
  // The braces matter: some browsers return a promise here, and React would treat it as a cleanup function.
  useEffect(() => { void end.current?.scrollIntoView({ block: 'end' }); }, [last?.draft, last?.steps.length, last?.status]);

  async function submit(text: string) {
    const trimmed = text.trim();
    if (!trimmed || busy) return;
    setBusy(true);
    setError('');
    setQuestion('');
    const key = crypto.randomUUID();
    const start: LiveRun = { id: key, question: trimmed, requestedBy: '', createdAt: '', status: 'Running', steps: [], plans: [], citations: [], grounded: false, draft: '' };
    setRuns((all) => [...all, start]);
    const tracker = trackRun(start, (previousId, next) => setRuns((all) => all.map((r) => (r.id === previousId ? next : r))));
    try {
      await ask(trimmed, last?.status === 'Completed' ? last.id : undefined, tracker.apply);
      if (tracker.current.steps.some(isWaiting)) {
        await refreshApprovals();
        if (supervisor) setDrawerOpen(true);
      }
    } catch (e) {
      setError(message(e));
      if (tracker.current.id === key) {
        setRuns((all) => all.filter((r) => r.id !== key)); // never started
        setQuestion(trimmed);
      }
    } finally {
      setBusy(false);
    }
  }

  async function onDecide(run: Run, callId: string, approve: boolean, reason: string) {
    setError('');
    try {
      await decide(run.id, callId, approve, reason, (event, data) =>
        setRuns((all) => all.map((r) => (r.id === run.id ? applyEvent(r, event, data) : r))));
    } catch (e) {
      setError(message(e));
    }
    const rest = supervisor ? await getApprovals().catch(() => []) : [];
    setApprovals(rest);
    if (rest.length === 0) setDrawerOpen(false);
  }

  const onSubmit = (e: FormEvent) => { e.preventDefault(); void submit(question); };
  const waitingCount = approvals.flatMap((r) => r.steps).filter(isWaiting).length;

  return (
    <div className="app">
      <header>
        <h1>Ops Agent</h1>
        {config?.demoMode && <span className="badge" title="Answers are made by simple rules, not by an AI model">Demo mode</span>}
        <span className="spacer" />
        {supervisor && <button className={waitingCount ? 'attention' : ''} onClick={() => setDrawerOpen(true)}>Approvals ({waitingCount})</button>}
        <span className="muted small user">{config?.user}</span>
      </header>
      {error && <div className="banner error" role="alert">{error}</div>}
      <main>
        <aside className="panel tools">
          <h2>Tools</h2>
          <p className="muted small">Read from the MCP server{config && ` over ${config.transport === 'Stdio' ? 'stdio' : 'HTTP'}`}.</p>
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
            {runs.map((r) => <RunView key={r.id} run={r} supervisor={supervisor} onSource={setSource} onReview={() => setDrawerOpen(true)} />)}
            <div ref={end} />
          </div>
          <form onSubmit={onSubmit}>
            <input aria-label="Your question" placeholder="Ask a question or request an action" value={question} maxLength={4000} onChange={(e) => setQuestion(e.target.value)} />
            <button className="primary" disabled={busy || !question.trim()}>{busy ? 'Working…' : 'Send'}</button>
          </form>
        </section>
      </main>
      {drawerOpen && <ApprovalDrawer runs={approvals} onDecide={onDecide} onClose={() => setDrawerOpen(false)} />}
      {source && !drawerOpen && (
        <aside className="drawer" aria-label="Source">
          <div className="drawer-head"><h2>Source {source.number}</h2><button onClick={() => setSource(undefined)}>Close</button></div>
          <h3>{source.title}</h3>
          <p className="muted small">{source.section} · version {source.version} · {source.documentId}</p>
          <blockquote>{source.text}</blockquote>
        </aside>
      )}
    </div>
  );
}
