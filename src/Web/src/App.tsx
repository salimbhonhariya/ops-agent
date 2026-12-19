import { useCallback, useEffect, useState } from 'react';
import { ask, decide, getApprovals, getConfig, getRun, getTools } from './api';
import { ApprovalDrawer } from './components/ApprovalDrawer';
import { Chat } from './components/Chat';
import { Compare } from './components/Compare';
import { ConductorPage } from './components/ConductorPage';
import { applyEvent, isWaiting, newRun, trackRun, type LiveRun } from './state';
import type { AppConfig, Citation, Level, Run, Tool } from './types';

const message = (e: unknown) => (e instanceof Error ? e.message : 'Something went wrong.');
type Page = 'compare' | 'chat' | 'conductor';

export function App() {
  const [config, setConfig] = useState<AppConfig>();
  const [tools, setTools] = useState<Tool[]>([]);
  const [page, setPage] = useState<Page>('compare');
  const [chat, setChat] = useState<LiveRun[]>([]);
  const [compared, setCompared] = useState<LiveRun[]>([]);
  const [approvals, setApprovals] = useState<Run[]>([]);
  const [drawerOpen, setDrawerOpen] = useState(false);
  const [source, setSource] = useState<Citation>();
  const [error, setError] = useState('');
  const [decisions, setDecisions] = useState(0);
  const showError = useCallback((e: unknown) => setError(message(e)), []);

  useEffect(() => {
    getConfig().then(setConfig).catch((e: unknown) => setError(message(e)));
    getTools().then(setTools).catch((e: unknown) => setError(message(e)));
  }, []);

  const supervisor = config?.isSupervisor ?? false;
  const refreshApprovals = useCallback(async () => {
    if (supervisor) setApprovals(await getApprovals());
  }, [supervisor]);

  const update = useCallback((id: string, change: (run: LiveRun) => LiveRun) => {
    const apply = (runs: LiveRun[]) => runs.map((r) => (r.id === id ? change(r) : r));
    setChat(apply);
    setCompared(apply);
  }, []);

  // Supervisors see requests from other people. People who asked see the result of a decision made elsewhere.
  const waitingIds = [...chat, ...compared].filter((r) => r.status === 'AwaitingApproval').map((r) => r.id).join();
  useEffect(() => {
    const poll = () => {
      refreshApprovals().catch(() => undefined);
      for (const id of waitingIds.split(',').filter(Boolean))
        getRun(id).then((run) => { if (run.status !== 'AwaitingApproval') update(id, () => ({ ...run, draft: '' })); }).catch(() => undefined);
    };
    poll();
    const timer = setInterval(poll, 5000);
    return () => clearInterval(timer);
  }, [refreshApprovals, update, waitingIds]);

  /** The work goes on at the server when the connection breaks, so keep asking for the result. */
  async function follow(id: string) {
    for (let tries = 0; tries < 200; tries++) {
      await new Promise((resolve) => setTimeout(resolve, 4000));
      const run = await getRun(id).catch(() => undefined);
      if (run) update(id, () => ({ ...run, draft: '' }));
      if (run && run.status !== 'Running') return;
    }
  }

  /** Starts a run and follows it. Returns false when it never started. */
  async function start(question: string, level: Level, show: (run: LiveRun) => void, previousRunId?: string): Promise<boolean> {
    const first = newRun(question, level);
    const tracker = trackRun(first, (previousId, next) => update(previousId, () => next));
    show(first);
    try {
      await ask(question, level, previousRunId, tracker.apply);
      if (tracker.current.steps.some(isWaiting)) await refreshApprovals();
      return true;
    } catch (e) {
      setError(message(e));
      const started = tracker.current.id !== first.id;
      if (started) void follow(tracker.current.id);
      if (!started) update(first.id, (r) => ({ ...r, status: 'Failed', error: message(e) }));
      return started;
    }
  }

  const askChat = (question: string) => {
    setError('');
    const last = chat.at(-1);
    return start(question, 'Agent', (run) => setChat((all) => [...all, run]), last?.status === 'Completed' ? last.id : undefined);
  };

  const compare = async (question: string, levels: Level[]) => {
    setError('');
    await Promise.all(levels.map((level) => start(question, level, (run) => setCompared((all) => [...all.filter((r) => r.level !== level), run]))));
  };

  async function onDecide(run: Run, callId: string, approve: boolean, reason: string) {
    setError('');
    try {
      await decide(run.id, callId, approve, reason, (event, data) => update(run.id, (r) => applyEvent(r, event, data)));
    } catch (e) {
      setError(message(e));
    }
    const rest = await getApprovals().catch(() => []);
    setApprovals(rest);
    setDecisions((n) => n + 1);
    if (rest.length === 0) setDrawerOpen(false);
  }

  const openPage = (next: Page) => { setPage(next); setSource(undefined); };
  const waitingCount = approvals.flatMap((r) => r.steps).filter(isWaiting).length;
  const shared = { supervisor, onSource: setSource, onReview: () => setDrawerOpen(true) };

  return (
    <div className="app">
      <header>
        <h1>Ops Agent</h1>
        <nav>
          <button aria-current={page === 'compare' ? 'page' : undefined} onClick={() => openPage('compare')}>Compare types</button>
          <button aria-current={page === 'chat' ? 'page' : undefined} onClick={() => openPage('chat')}>Agent chat</button>
          {supervisor && <button aria-current={page === 'conductor' ? 'page' : undefined} onClick={() => openPage('conductor')}>Conductor</button>}
        </nav>
        {config?.demoMode && <span className="badge" title="Simple rules stand in for the AI model">Demo mode</span>}
        <span className="spacer" />
        {supervisor && <button className={waitingCount ? 'attention' : ''} onClick={() => setDrawerOpen(true)}>Approvals ({waitingCount})</button>}
        <span className="muted small user">{config?.user}</span>
      </header>
      {error && <div className="banner error" role="alert">{error}</div>}
      {page === 'compare'
        ? <Compare runs={compared} demoMode={config?.demoMode ?? false} onRun={compare} {...shared} />
        : page === 'conductor' ? <ConductorPage onError={showError} onReview={() => setDrawerOpen(true)} refreshKey={decisions} />
        : <Chat runs={chat} tools={tools} transport={config?.transport} onAsk={askChat} {...shared} />}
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
