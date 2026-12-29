"use client";

import { useState, type FormEvent } from "react";
import type { components } from "../../api/generated/schema";
import { createIdentityAdministrationGateway } from "../identity/identity-administration-client";
import { accessMessage, type Scope } from "./workflow";
import styles from "./access.module.css";
import { Button } from "@/components/workspace-kit/button";
import { Field } from "@/components/workspace-kit/field";

type Schemas = components["schemas"];
type Profile = Schemas["IdentityProfileDto"];
export type ScopeChoice = Schemas["AccessScopeChoiceDto"];

/** Shows only the first letter and the domain, like the delegation recipient lookup on the server. */
export function maskEmail(email: string) {
  const at = email.lastIndexOf("@");
  return at <= 0 ? "***" : `${email[0]}***${email.slice(at)}`;
}

/** Finds people by name or email through the scoped, audited account directory: it lists only people the actor may already review. */
export function PersonPicker({ id, actorId, disabled, onPick, onEdit }: { id: string; actorId: string; disabled: boolean; onPick: (person: Profile) => void; onEdit?: () => void }) {
  const [gateway] = useState(() => createIdentityAdministrationGateway());
  const [term, setTerm] = useState("");
  const [people, setPeople] = useState<readonly Profile[] | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  async function search(event: FormEvent) {
    event.preventDefault();
    if (term.trim().length < 2) return;
    setBusy(true); setError(null);
    try { setPeople((await gateway.profiles(actorId, term)).items); } catch (failure) { setPeople(null); setError(failure); } finally { setBusy(false); }
  }
  return <div>
    <form onSubmit={search} className={styles.lookup}>
      <Field id={id} label="Nama atau email" width="search" help="Hanya orang dalam cakupan yang boleh Anda tinjau yang ditampilkan.">
        <input value={term} onChange={event => { setTerm(event.target.value); setPeople(null); onEdit?.(); }} autoComplete="off" minLength={2} maxLength={80} required disabled={disabled || busy} /></Field>
      <Button variant="secondary" type="submit" disabled={disabled || busy || term.trim().length < 2} busy={busy}>Cari orang</Button>
    </form>
    {error !== null && <p role="alert" className={styles.help}>{accessMessage(error)}</p>}
    {people && (people.length === 0 ? <p className={styles.help}>Tidak ada orang yang cocok dalam cakupan Anda.</p>
      : <ul className={styles.personResults} aria-label="Hasil pencarian orang">{people.map(person => <li key={person.userId}>
        <span><strong>{person.displayName ?? "Nama belum ditetapkan"}</strong> <small>{maskEmail(person.verifiedEmail)}</small></span>
        <Button variant="secondary" type="button" disabled={disabled} onClick={() => onPick(person)}>Pilih {person.displayName ?? maskEmail(person.verifiedEmail)}</Button>
      </li>)}</ul>)}
  </div>;
}

const scopeFieldKinds = { organizationId: null, branchId: "branch", divisionId: "division", shopId: "shop", channelId: "channel", warehouseId: "warehouse" } as const;
type ScopeField = keyof typeof scopeFieldKinds;

/** Unit choices by name for one scope field; children are limited to the unit chosen above them. */
export function scopeOptions(choices: readonly ScopeChoice[], scope: Scope, field: ScopeField): readonly ScopeChoice[] {
  const kind = field === "organizationId" ? (scope.kind.startsWith("fulfillment") ? "fulfillmentOrganization" : "buyingOrganization") : scopeFieldKinds[field];
  const parent = field === "branchId" || field === "shopId" || field === "channelId" ? scope.organizationId
    : field === "divisionId" ? scope.branchId : field === "warehouseId" ? scope.shopId : null;
  return choices.filter(choice => choice.kind === kind && (field === "organizationId" || choice.parentId === parent));
}

export function ScopeSelect({ field, label, choices, value, required, onChange }: {
  field: ScopeField; label: string; choices: readonly ScopeChoice[]; value: Scope; required: boolean; onChange: (scope: Scope) => void;
}) {
  const options = scopeOptions(choices, value, field);
  return <Field id={"access-scope-" + field} label={label}><select required={required} value={value[field] ?? ""} onChange={event => {
    const next = { ...value, [field]: event.target.value || null };
    // A changed parent clears the units chosen under it.
    if (field === "organizationId") Object.assign(next, { branchId: null, divisionId: null, shopId: null, channelId: null, warehouseId: null });
    if (field === "branchId") next.divisionId = null;
    if (field === "shopId") next.warehouseId = null;
    onChange(next);
  }}><option value="">{options.length === 0 ? "Tidak ada unit yang dapat dipilih" : "Pilih unit"}</option>
    {options.map(choice => <option key={choice.id} value={choice.id}>{choice.name}</option>)}
  </select></Field>;
}
