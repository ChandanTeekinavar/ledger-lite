import { useCallback, useEffect, useState } from 'react';
import { api } from '../api.js';
import InvoiceForm from './InvoiceForm.jsx';
import { formatMoney } from './format.js';

export default function InvoiceList() {
  const [data, setData] = useState(null);
  const [error, setError] = useState(null);

  const load = useCallback(async () => {
    try {
      setError(null);
      setData(await api.listInvoices({ limit: 50 }));
    } catch (e) {
      setError(e.message);
    }
  }, []);

  useEffect(() => {
    load();
  }, [load]);

  return (
    <div className="grid">
      <section className="card">
        <h2>Invoices</h2>
        {error && <p className="error" role="alert">Could not load invoices: {error}</p>}
        {!data && !error && <p className="muted">Loading…</p>}
        {data && data.items.length === 0 && <p className="muted">No invoices yet. Create one.</p>}
        {data && data.items.length > 0 && (
          <table className="table">
            <thead>
              <tr>
                <th>Number</th>
                <th>Customer</th>
                <th className="num">Amount</th>
                <th>Issued</th>
                <th className="num">Receipts</th>
              </tr>
            </thead>
            <tbody>
              {data.items.map((inv) => (
                <tr key={inv.id}>
                  <td><a href={`#/invoices/${inv.id}`}>{inv.number}</a></td>
                  <td>{inv.customer_name}</td>
                  <td className="num">{formatMoney(inv.amount, inv.currency)}</td>
                  <td>{inv.issued_on}</td>
                  <td className="num">{inv.receipt_count}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
        {data && <p className="muted small">{data.total} invoice(s)</p>}
      </section>
      <section className="card">
        <h2>New invoice</h2>
        <InvoiceForm onCreated={load} />
      </section>
    </div>
  );
}
