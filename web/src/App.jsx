import { useEffect, useState } from 'react';
import InvoiceList from './components/InvoiceList.jsx';
import InvoiceDetail from './components/InvoiceDetail.jsx';

// Minimal hash router: "#/" = list, "#/invoices/<id>" = detail. No server rewrites needed.
function parseHash(hash) {
  const m = hash.match(/^#\/invoices\/([0-9a-f-]{36})$/i);
  return m ? { view: 'detail', id: m[1] } : { view: 'list' };
}

export default function App() {
  const [route, setRoute] = useState(() => parseHash(window.location.hash));

  useEffect(() => {
    const onChange = () => setRoute(parseHash(window.location.hash));
    window.addEventListener('hashchange', onChange);
    return () => window.removeEventListener('hashchange', onChange);
  }, []);

  return (
    <div className="app">
      <header className="topbar">
        <a href="#/" className="brand">LedgerLite</a>
        <span className="tagline">Invoices &amp; receipts</span>
      </header>
      <main className="content">
        {route.view === 'detail' ? <InvoiceDetail id={route.id} /> : <InvoiceList />}
      </main>
    </div>
  );
}
