// Thin client for the LedgerLite API. Relative /api by default (same origin).
const BASE = (import.meta.env.VITE_API_BASE_URL || '').replace(/\/$/, '');

export class ApiError extends Error {
  constructor(status, message) {
    super(message);
    this.status = status;
  }
}

async function request(path, options = {}) {
  const res = await fetch(`${BASE}${path}`, options);
  const isJson = (res.headers.get('content-type') || '').includes('application/json');
  const body = isJson ? await res.json() : null;
  if (!res.ok) {
    const detail = body?.detail;
    const message = Array.isArray(detail)
      ? detail.map((d) => `${(d.loc || []).slice(1).join('.')}: ${d.msg}`).join('; ')
      : detail || `${res.status} ${res.statusText}`;
    throw new ApiError(res.status, message);
  }
  return body;
}

export const api = {
  listInvoices: ({ limit = 20, offset = 0 } = {}) => request(`/api/invoices?limit=${limit}&offset=${offset}`),
  getInvoice: (id) => request(`/api/invoices/${id}`),
  createInvoice: (data) =>
    request('/api/invoices', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(data),
    }),
  uploadReceipt: (invoiceId, file) => {
    const form = new FormData();
    form.append('file', file);
    return request(`/api/invoices/${invoiceId}/receipts`, { method: 'POST', body: form });
  },
  pdfUrl: (receipt) => (receipt.pdf_url ? `${BASE}${receipt.pdf_url}` : null),
};
