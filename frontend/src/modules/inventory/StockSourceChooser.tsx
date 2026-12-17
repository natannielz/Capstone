"use client";

import { useEffect, useId, useRef, useState } from 'react';
import common from '../administration/access.module.css';
import { AccessFailure } from '../administration/workflow';
import { createStockSourceGateway } from './stock-source-client';
import { createStockSourceRevisionGateway } from './stock-source-revision-client';
import { sourceLocationKey } from './stock-source-workflow';

type Warehouse = Awaited<ReturnType<ReturnType<typeof createStockSourceGateway>['warehouses']>>[number];
type Choice = { id: string; text: string };
// shortcut: lists at most 10 pages of 25 sources per warehouse, upgrade to a search box when one warehouse holds more.
const maxPages = 10;

/** Picks a stock source by warehouse and name. The caller keeps the stored id; people never type or read it. */
export function StockSourceChooser({ actorId, value, disabled, recovery = false, onChange }: {
  actorId: string; value: string; disabled: boolean; recovery?: boolean; onChange: (poolId: string) => void;
}) {
  const suffix = recovery ? ' semula' : '';
  const [gateways] = useState(() => ({ source: createStockSourceGateway(), revision: createStockSourceRevisionGateway() }));
  const [warehouses, setWarehouses] = useState<Warehouse[] | null>(null), [warehouse, setWarehouse] = useState(''), [sources, setSources] = useState<Choice[] | null>(null);
  const [failed, setFailed] = useState(false), [denied, setDenied] = useState(false), [attempt, setAttempt] = useState(0), generation = useRef(0), uid = useId();
  useEffect(() => {
    const controller = new AbortController();
    void gateways.source.warehouses(actorId, 'inventory-source-history', controller.signal)
      .then(items => { if (!controller.signal.aborted) setWarehouses(items); })
      .catch(error => { if (controller.signal.aborted) return; if (error instanceof AccessFailure && error.status === 403) setDenied(true); else setFailed(true); });
    return () => controller.abort();
  }, [actorId, gateways, attempt]);
  const choose = async (key: string) => {
    const mine = ++generation.current; setWarehouse(key); setSources(null); setFailed(false); onChange('');
    const place = warehouses?.find(item => sourceLocationKey(item.location) === key)?.location; if (!place) return;
    try {
      const found: Choice[] = []; let total = 0;
      for (let page = 0; page < maxPages; page++) {
        const result = await gateways.revision.sources(actorId, place, page * 25);
        if (mine !== generation.current) return;
        found.push(...result.items.map(item => ({ id: item.physicalPoolId, text: item.settings.label + ' · ' + item.settings.physicalKey })));
        total = Number(result.total); if (found.length >= total) break;
      }
      setSources(found);
    } catch (error) { if (mine === generation.current) { if (error instanceof AccessFailure && error.status === 403) setDenied(true); else setFailed(true); } }
  };
  if (denied) return <label><span id={uid + 'f'}>Referensi alokasi{suffix}</span><input aria-labelledby={uid + 'f'} aria-describedby={uid + 'h'} inputMode="numeric" maxLength={19} value={value}
    disabled={disabled} onChange={event => onChange(event.target.value)} /><small id={uid + 'h'} className={common.help}>Akun ini tidak punya akses ke daftar sumber stok. Isi nomor yang tertera pada permintaan.</small></label>;
  return <>
    <label><span id={uid + 'w'}>Gudang dan kanal{suffix}</span><select aria-labelledby={uid + 'w'} value={warehouse} disabled={disabled || warehouses === null} onChange={event => void choose(event.target.value)}>
      <option value="">{warehouses === null && !failed ? 'Memuat gudang…' : 'Pilih gudang dan kanal'}</option>
      {warehouses?.map(item => <option key={sourceLocationKey(item.location)} value={sourceLocationKey(item.location)}>
        {item.organizationName} / {item.shopName} / {item.warehouseName} / {item.channelName}</option>)}</select></label>
    <label><span id={uid + 's'}>Sumber stok{suffix}</span><select aria-labelledby={uid + 's'} value={value} disabled={disabled || !warehouse || sources === null} onChange={event => onChange(event.target.value)}>
      <option value="">{warehouse && sources === null && !failed ? 'Memuat sumber…' : 'Pilih sumber stok'}</option>
      {sources?.map(item => <option key={item.id} value={item.id}>{item.text}</option>)}</select></label>
    {failed && <p role="alert" className={common.help}>Daftar gudang atau sumber belum dapat dimuat. Periksa koneksi, lalu coba lagi. <button type="button" onClick={() => { setFailed(false); setWarehouses(null); setWarehouse(''); setSources(null); setAttempt(count => count + 1); }}>Coba lagi</button></p>}
    {warehouses?.length === 0 && <p className={common.help}>Belum ada gudang untuk tugas ini. Periksa penugasan dan verifikasi akun.</p>}
    {warehouse && sources?.length === 0 && <p className={common.help}>Belum ada sumber stok di gudang ini.</p>}
  </>;
}

/** Picks a pending proposal by what it says. Accounts that cannot read the list type the number on the request instead. */
export function ProposalChooser({ label, value, disabled, readable, options, onChange }: {
  label: string; value: string; disabled: boolean; readable: boolean; options: { id: string; text: string }[]; onChange: (id: string) => void;
}) {
  const uid = useId();
  if (!readable) return <label><span id={uid + 'f'}>Referensi pengajuan</span><input aria-labelledby={uid + 'f'} aria-describedby={uid + 'h'} inputMode="numeric" maxLength={19} value={value}
    disabled={disabled} onChange={event => onChange(event.target.value)} /><small id={uid + 'h'} className={common.help}>Akun ini tidak punya akses ke daftar pengajuan. Isi nomor yang tertera pada permintaan.</small></label>;
  return <label><span id={uid + 's'}>{label}</span><select aria-labelledby={uid + 's'} required value={value} disabled={disabled} onChange={event => onChange(event.target.value)}>
    <option value="">{options.length ? 'Pilih pengajuan' : 'Belum ada pengajuan yang menunggu'}</option>{options.map(item => <option key={item.id} value={item.id}>{item.text}</option>)}</select>
    <small className={common.help}>Daftar mengikuti halaman riwayat yang sedang dibuka; buka halaman riwayat berikutnya untuk pengajuan yang lebih lama.</small></label>;
}
