/** First sentence and the remainder; the remainder is empty when the copy is short enough to read at a glance. */
export function splitLead(text: string): [lead: string, rest: string] {
  const copy = text.trim(), match = /^(.{20,}?[.!?])\s+(\p{Lu}.*)$/u.exec(copy);
  return match && copy.length > 110 && match[2]!.length >= 40 ? [match[1]!, match[2]!] : [copy, ""];
}

/**
 * Explanatory copy without the wall of text: the first sentence stays, the rest opens with "Selengkapnya". Never use it for
 * errors, warnings before a decision, or anything the person must read to act safely.
 */
export function MoreText({ children, className }: { children: string; className?: string }) {
  const [lead, rest] = splitLead(children);
  if (!lead) return null;
  if (!rest) return <p className={className}>{lead}</p>;
  return <div className="more-text"><p className={className}>{lead}</p><details className="disclosure"><summary>Selengkapnya</summary><p className={className}>{rest}</p></details></div>;
}
