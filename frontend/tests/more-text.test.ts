import assert from "node:assert/strict";
import test from "node:test";
import { renderToStaticMarkup } from "react-dom/server";
import { MoreText, splitLead } from "../src/components/workspace-kit/more-text";

const long = "Catat pembukaan koli dan kondisi barang dengan video asli. Semua hasil tetap dalam karantina sampai pencocokan dan penempatan diselesaikan.";

test("long copy keeps its first sentence and moves the rest behind the disclosure", () => {
  assert.deepEqual(splitLead(long), ["Catat pembukaan koli dan kondisi barang dengan video asli.", "Semua hasil tetap dalam karantina sampai pencocokan dan penempatan diselesaikan."]);
  const html = renderToStaticMarkup(MoreText({ className: "x", children: long }));
  assert.match(html, /<p class="x">Catat[^<]*asli\.<\/p><details class="disclosure"><summary>Selengkapnya<\/summary><p class="x">Semua/);
});

test("short copy, one long sentence and a short remainder stay whole", () => {
  for (const text of ["Pilih toko. Lalu lanjut.", "Satu kalimat yang panjang sekali ".repeat(6).trim() + ".", "Kalimat pembuka yang cukup panjang untuk melewati batas tampilan satu baris pada layar lebar ponsel. Lalu selesai."])
    assert.deepEqual(splitLead(text), [text, ""]);
  assert.doesNotMatch(renderToStaticMarkup(MoreText({ children: "Pilih toko." })), /details/);
});

test("amounts and abbreviations do not end the first sentence", () => {
  const text = "Batas belanja Rp1.500.000 berlaku untuk no. 12 pada cabang ini. Pengajuan di atasnya menunggu keputusan penyetuju cabang yang berbeda.";
  assert.equal(splitLead(text)[0], "Batas belanja Rp1.500.000 berlaku untuk no. 12 pada cabang ini.");
});
