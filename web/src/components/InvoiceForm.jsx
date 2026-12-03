import { useState } from 'react';
import { api } from '../api.js';

const EMPTY = { customer_name: '', customer_email: '', amount: '', currency: 'INR', description: '', due_on: '' };

export default function InvoiceForm({ onCreated }) {
  const [form, setForm] = useState(EMPTY);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState(null);
  const [created, setCreated] = useState(null);

  const set = (field) => (e) => setForm({ ...form, [field]: e.target.value });

  async function submit(e) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const payload = { customer_name: form.customer_name, amount: form.amount, currency: form.currency };
      if (form.customer_email) payload.customer_email = form.customer_email;
      if (form.description) payload.description = form.description;
      if (form.due_on) payload.due_on = form.due_on;
      const inv = await api.createInvoice(payload);
      setCreated(inv);
      setForm(EMPTY);
      onCreated?.(inv);
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  return (
    <form onSubmit={submit} className="form" aria-label="Create invoice">
      <label>
        Customer name
        <input value={form.customer_name} onChange={set('customer_name')} required maxLength={200} />
      </label>
      <label>
        Customer email
        <input type="email" value={form.customer_email} onChange={set('customer_email')} />
      </label>
      <div className="row">
        <label>
          Amount
          <input type="number" min="0.01" step="0.01" value={form.amount} onChange={set('amount')} required />
        </label>
        <label>
          Currency
          <select value={form.currency} onChange={set('currency')}>
            {['INR', 'USD', 'EUR', 'GBP'].map((c) => <option key={c}>{c}</option>)}
          </select>
        </label>
      </div>
      <label>
        Due on
        <input type="date" value={form.due_on} onChange={set('due_on')} />
      </label>
      <label>
        Description
        <textarea rows={2} value={form.description} onChange={set('description')} maxLength={2000} />
      </label>
      {error && <p className="error" role="alert">{error}</p>}
      {created && (
        <p className="success">
          Created <a href={`#/invoices/${created.id}`}>{created.number}</a>
        </p>
      )}
      <button type="submit" disabled={busy}>{busy ? 'Creating…' : 'Create invoice'}</button>
    </form>
  );
}
