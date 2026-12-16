'use client';

import { useCallback, useEffect, useState } from 'react';
import { createIdentityGateway } from '../identity/identity-client';
import { IdentityFailure, sessionTiming, type IdentitySession } from '../identity/identity-workflow';
import { createAccessGateway } from '../administration/access-client';
import { AccessFailure } from '../administration/workflow';
import { HISTORY_PAGE_SIZE, branchHistoryLabel, createBranchHistoryGateway, type BranchHistoryOrder, type BranchHistoryTarget } from './branch-history-client';
import { requestContextKey } from './branch-request-state';
import { orderNumber } from '@/lib/document-numbers';
import { formatDateTime, formatDisplayMoney } from '@/lib/format';
import { Badge } from '@/components/workspace-kit/badge';
import { DataList } from '@/components/workspace-kit/data-list';
import { Field } from '@/components/workspace-kit/field';
import { PageHeader } from '@/components/workspace-kit/page-header';
import { Section } from '@/components/workspace-kit/section';
import { SessionAccessState } from '@/components/workspace-kit/session-access-state';
import { StateView } from '@/components/workspace-kit/state-view';
import common from '../administration/access.module.css';

type Account = { actorId: string; targets: BranchHistoryTarget[]; session: IdentitySession; observedAt: number };
export function BranchHistoryWorkspace() {
  const [identity] = useState(() => createIdentityGateway()), [access] = useState(() => createAccessGateway()), [gateway] = useState(() => createBranchHistoryGateway());
  const [account, setAccount] = useState<Account | null>(null), [error, setError] = useState<unknown>(null), [loading, setLoading] = useState(true), [revision, setRevision] = useState(0), [elapsed, setElapsed] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    void (async () => {
      setLoading(true); setAccount(null); setError(null);
      try {
        const session = await identity.session(controller.signal), observedAt = performance.now(); if (controller.signal.aborted) return;
        if (!session.authenticated || !session.account) throw new IdentityFailure(401, 'unauthenticated');
        const scope = await access.current(); if (controller.signal.aborted) return;
        if (scope.userId !== session.account.userId) throw new AccessFailure(409, 'actor_changed');
        if (!scope.allowedActions.includes('history.read')) throw new AccessFailure(403, 'scope_denied');
        const targets = await gateway.targets(scope.userId, controller.signal); if (controller.signal.aborted) return;
        if (sessionTiming(session, performance.now() - observedAt).expired) throw new IdentityFailure(401, 'session_expired');
        setAccount({ actorId: scope.userId, targets, session, observedAt }); setElapsed(performance.now() - observedAt);
      } catch (failure) { if (!controller.signal.aborted) setError(failure); }
      finally { if (!controller.signal.aborted) setLoading(false); }
    })();
    return () => controller.abort();
  }, [identity, access, gateway, revision]);
  useEffect(() => {
    const timer = window.setInterval(() => { if (account) setElapsed(performance.now() - account.observedAt); }, 1000);
    const restored = (event: PageTransitionEvent) => { if (event.persisted) { setAccount(null); setRevision(value => value + 1); } };
    window.addEventListener('pageshow', restored); return () => { window.clearInterval(timer); window.removeEventListener('pageshow', restored); };
  }, [account]);
  const lost = useCallback((failure: unknown) => { setAccount(null); setError(failure); }, []);
  const expired = account !== null && sessionTiming(account.session, elapsed).expired;
  return <main className={common.page}><PageHeader title="Riwayat cabang nonaktif" description="Riwayat ini hanya untuk dibaca." />
    {loading ? <StateView kind="loading" title="Memeriksa akun dan akses…" /> : !account || expired
      ? <SessionAccessState kind={account ? 'expired' : undefined} error={error} returnPath="/ordering/history" onRetry={() => setRevision(value => value + 1)} />
      : <BranchHistory key={account.actorId + ':' + account.observedAt} account={account} gateway={gateway} onLost={lost} />}
  </main>;
}

function BranchHistory({ account, gateway, onLost }: { account: Account; gateway: ReturnType<typeof createBranchHistoryGateway>; onLost: (failure: unknown) => void }) {
  const [view, setView] = useState({ target: account.targets[0]!, offset: 0 }), [page, setPage] = useState<{ total: number; items: BranchHistoryOrder[] } | null>(null);
  const [error, setError] = useState<unknown>(null), [reload, setReload] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    void (async () => {
      setPage(null); setError(null);
      try { const result = await gateway.orders(account.actorId, view.target.context, view.offset, controller.signal); if (!controller.signal.aborted) setPage(result); }
      catch (failure) {
        if (controller.signal.aborted) return;
        // A withdrawn grant or ended session closes the page; an order that fails its integrity check is only this list's problem.
        if (failure instanceof AccessFailure && (failure.status === 401 || failure.code === 'actor_changed' || failure.status === 403 && failure.code !== 'order_unavailable')) onLost(failure);
        else setError(failure);
      }
    })();
    return () => controller.abort();
  }, [gateway, account.actorId, view, reload, onLost]);
  const { target, offset } = view, label = branchHistoryLabel(target);
  return <div className="ui-stack">
    {account.targets.length > 1 && <Field id="branch-history-target" label="Cabang">
      <select value={requestContextKey(target.context)} onChange={event => { const chosen = account.targets.find(item => requestContextKey(item.context) === event.target.value); if (chosen) setView({ target: chosen, offset: 0 }); }}>
        {account.targets.map(item => <option key={requestContextKey(item.context)} value={requestContextKey(item.context)}>{branchHistoryLabel(item)}</option>)}
      </select>
    </Field>}
    <Section title={label} id="branch-history-orders" busy={page === null && error === null} actions={target.status === 'suspended' ? <Badge tone="neutral" label="Nonaktif" /> : <Badge tone="success" label="Aktif" />}>
      <DataList label="Riwayat pesanan" items={page?.items ?? []} getKey={order => order.id} loading={page === null && error === null}
        renderTitle={order => orderNumber(order.id)} renderMeta={order => formatDateTime(order.orderedAt) + ' · ' + formatDisplayMoney(order.currency, order.total)}
        renderContent={order => <ul className="data-list-meta">{order.lines.map((line, index) => <li key={index}>{line.itemName} · {line.packages} {line.packageLabel}</li>)}</ul>}
        error={error === null ? undefined : { message: error instanceof AccessFailure && error.code === 'order_unavailable' ? 'Salah satu pesanan tidak lolos pemeriksaan data. Hubungi administrator.' : 'Periksa koneksi, lalu coba lagi.', onRetry: () => setReload(value => value + 1) }}
        empty={{ title: 'Belum ada pesanan' }}
        pagination={{ start: offset + 1, end: offset + (page?.items.length ?? 0), total: page?.total, hasPrevious: offset > 0, hasNext: page !== null && offset + HISTORY_PAGE_SIZE < page.total,
          onPrevious: () => setView({ target, offset: offset - HISTORY_PAGE_SIZE }), onNext: () => setView({ target, offset: offset + HISTORY_PAGE_SIZE }) }} />
    </Section>
  </div>;
}
