import { useCallback, useEffect, useState } from 'react';
import { api } from '../api.js';
import { formatBytes, formatMoney } from './format.js';

export const POLL_MS = 2000;
const IN_PROGRESS = new Set(['pending', 'processing']);

export default function InvoiceDetail({ id, pollMs = POLL_MS }) {
  const [invoice, setInvoice] = useState(null);
  const [error, setError] = useState(null);
  const [file, setFile] = useState(null);
  const [uploading, setUploading] = useState(false);
  const [uploadError, setUploadError] = useState(null);

  const load = useCallback(async () => {
    try {
      setInvoice(await api.getInvoice(id));
      setError(null);
    } catch (e) {
      setError(e.message);
    }
  }, [id]);

  useEffect(() => {
    load();
  }, [load]);

  // Poll while any receipt is still waiting for its PDF.
  const waiting = invoice?.receipts?.some((r) => IN_PROGRESS.has(r.pdf_status));
  useEffect(() => {
    if (!waiting) return undefined;
    const t = setInterval(load, pollMs);
    return () => clearInterval(t);
  }, [waiting, load, pollMs]);

  async function upload(e) {
    e.preventDefault();
    if (!file) return;
    setUploading(true);
    setUploadError(null);
    try {
      await api.uploadReceipt(id, file);
      setFile(null);
      e.target.reset();
      await load();
    } catch (err) {
      setUploadError(err.message);
    } finally {
      setUploading(false);
    }
  }

  if (error) return <p className="error" role="alert">Could not load invoice: {error}</p>;
  if (!invoice) return <p className="muted">Loading…</p>;

  return (
    <div className="grid">
      <section className="card">
        <p><a href="#/">← All invoices</a></p>
        <h2>{invoice.number}</h2>
        <dl className="facts">
          <dt>Customer</dt><dd>{invoice.customer_name}</dd>
          {invoice.customer_email && (<><dt>Email</dt><dd>{invoice.customer_email}</dd></>)}
          <dt>Amount</dt><dd>{formatMoney(invoice.amount, invoice.currency)}</dd>
          <dt>Issued</dt><dd>{invoice.issued_on}</dd>
          {invoice.due_on && (<><dt>Due</dt><dd>{invoice.due_on}</dd></>)}
          <dt>Status</dt><dd>{invoice.status}</dd>
          {invoice.description && (<><dt>Description</dt><dd>{invoice.description}</dd></>)}
        </dl>

        <h3>Receipts</h3>
        {invoice.receipts.length === 0 && <p className="muted">No receipts uploaded.</p>}
        {invoice.receipts.length > 0 && (
          <table className="table">
            <thead>
              <tr><th>File</th><th className="num">Size</th><th>PDF summary</th></tr>
            </thead>
            <tbody>
              {invoice.receipts.map((r) => (
                <tr key={r.id}>
                  <td>{r.filename}</td>
                  <td className="num">{formatBytes(r.size_bytes)}</td>
                  <td>
                    <span className={`badge badge-${r.pdf_status}`}>{r.pdf_status}</span>{' '}
                    {r.pdf_status === 'done' && (
                      <a href={api.pdfUrl(r)} download>Download PDF</a>
                    )}
                    {r.pdf_status === 'failed' && r.last_error && (
                      <span className="muted small" title={r.last_error}> (see error)</span>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>

      <section className="card">
        <h2>Upload receipt</h2>
        <form onSubmit={upload} className="form" aria-label="Upload receipt">
          <label>
            Receipt file (PNG, JPEG or PDF, max 10 MB)
            <input
              type="file"
              accept="image/png,image/jpeg,application/pdf"
              onChange={(e) => setFile(e.target.files?.[0] ?? null)}
            />
          </label>
          {uploadError && <p className="error" role="alert">{uploadError}</p>}
          <button type="submit" disabled={!file || uploading}>{uploading ? 'Uploading…' : 'Upload'}</button>
        </form>
        <p className="muted small">The worker turns each receipt into a PDF summary. Status refreshes automatically.</p>
      </section>
    </div>
  );
}
