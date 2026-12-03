import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import App from './App.jsx';
import InvoiceDetail from './components/InvoiceDetail.jsx';

const ID = '11111111-2222-3333-4444-555555555555';

function json(body, status = 200) {
  return Promise.resolve(
    new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } }),
  );
}

const invoice = (overrides = {}) => ({
  id: ID,
  number: 'INV-20261203-ABC123',
  customer_name: 'Acme Traders',
  customer_email: null,
  description: null,
  amount: '1499.50',
  currency: 'INR',
  status: 'open',
  issued_on: '2026-12-03',
  due_on: null,
  created_at: '2026-12-03T10:00:00Z',
  receipt_count: 0,
  receipts: [],
  ...overrides,
});

const receipt = (status) => ({
  id: 'r1', invoice_id: ID, filename: 'receipt.png', content_type: 'image/png', size_bytes: 2048,
  sha256: 'a'.repeat(64), pdf_status: status, attempts: 1, last_error: null,
  created_at: '2026-12-03T10:00:00Z', processed_at: null,
  pdf_url: status === 'done' ? '/api/receipts/r1/pdf' : null,
});

describe('invoice list', () => {
  it('lists invoices from the API', async () => {
    vi.spyOn(globalThis, 'fetch').mockImplementation(() =>
      json({ items: [invoice({ receipt_count: 2 })], total: 1, limit: 50, offset: 0 }),
    );
    render(<App />);
    expect(await screen.findByText('INV-20261203-ABC123')).toHaveAttribute('href', `#/invoices/${ID}`);
    expect(screen.getByText('Acme Traders')).toBeInTheDocument();
    expect(screen.getByText('1 invoice(s)')).toBeInTheDocument();
    expect(fetch).toHaveBeenCalledWith('/api/invoices?limit=50&offset=0', {});
  });

  it('shows an error when the API fails', async () => {
    vi.spyOn(globalThis, 'fetch').mockImplementation(() => json({ detail: 'boom' }, 500));
    render(<App />);
    expect(await screen.findByRole('alert')).toHaveTextContent('boom');
  });

  it('creates an invoice and refreshes the list', async () => {
    const user = userEvent.setup();
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation((url, opts = {}) => {
      if (opts.method === 'POST') return json(invoice(), 201);
      return json({ items: [], total: 0, limit: 50, offset: 0 });
    });
    render(<App />);
    await screen.findByText('No invoices yet. Create one.');

    await user.type(screen.getByLabelText('Customer name'), 'Acme Traders');
    await user.type(screen.getByLabelText('Amount'), '1499.50');
    await user.click(screen.getByRole('button', { name: 'Create invoice' }));

    expect(await screen.findByText(/Created/)).toBeInTheDocument();
    const post = fetchMock.mock.calls.find(([, o]) => o?.method === 'POST');
    expect(JSON.parse(post[1].body)).toEqual({ customer_name: 'Acme Traders', amount: '1499.50', currency: 'INR' });
    expect(fetchMock.mock.calls.filter(([, o]) => !o?.method).length).toBeGreaterThanOrEqual(2);
  });
});

describe('invoice detail', () => {
  it('polls until the PDF is ready and shows the download link', async () => {
    const responses = [
      invoice({ receipts: [receipt('pending')] }),
      invoice({ receipts: [receipt('processing')] }),
      invoice({ receipts: [receipt('done')] }),
    ];
    let call = 0;
    vi.spyOn(globalThis, 'fetch').mockImplementation(() => json(responses[Math.min(call++, 2)]));

    render(<InvoiceDetail id={ID} pollMs={20} />);
    expect(await screen.findByText('pending')).toBeInTheDocument();
    const link = await screen.findByRole('link', { name: 'Download PDF' }, { timeout: 2000 });
    expect(link).toHaveAttribute('href', '/api/receipts/r1/pdf');

    const callsWhenDone = call;
    await new Promise((r) => setTimeout(r, 80));
    expect(call).toBe(callsWhenDone); // polling stopped
  });

  it('uploads a receipt as multipart form data', async () => {
    const user = userEvent.setup();
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation((url, opts = {}) =>
      opts.method === 'POST' ? json(receipt('pending'), 202) : json(invoice()),
    );
    render(<InvoiceDetail id={ID} />);
    await screen.findByText('No receipts uploaded.');

    const file = new File([new Uint8Array([137, 80, 78, 71])], 'receipt.png', { type: 'image/png' });
    await user.upload(screen.getByLabelText(/Receipt file/), file);
    await user.click(screen.getByRole('button', { name: 'Upload' }));

    await waitFor(() => expect(fetchMock.mock.calls.some(([, o]) => o?.method === 'POST')).toBe(true));
    const [url, opts] = fetchMock.mock.calls.find(([, o]) => o?.method === 'POST');
    expect(url).toBe(`/api/invoices/${ID}/receipts`);
    expect(opts.body.get('file').name).toBe('receipt.png');
  });

  it('shows API validation errors on upload', async () => {
    const user = userEvent.setup();
    vi.spyOn(globalThis, 'fetch').mockImplementation((url, opts = {}) =>
      opts.method === 'POST' ? json({ detail: 'file exceeds 10 MB' }, 413) : json(invoice()),
    );
    render(<InvoiceDetail id={ID} />);
    await screen.findByText('No receipts uploaded.');
    await user.upload(screen.getByLabelText(/Receipt file/), new File(['x'], 'a.png', { type: 'image/png' }));
    await user.click(screen.getByRole('button', { name: 'Upload' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('file exceeds 10 MB');
  });
});
