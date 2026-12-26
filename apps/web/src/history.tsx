import { useEffect, useState } from 'react';
import { ChevronLeft, ChevronRight, History, LineChart, RefreshCw } from 'lucide-react';
import { api, message, sourceLabels } from './api';

type Session = {
  ref: string;
  name: string;
  source: keyof typeof sourceLabels;
  session: string;
  start: string;
  end: string;
  playedMs: string;
  endReason: 'menu' | 'restart' | 'final' | null;
  receivedAt: string;
  closed: boolean;
  errors: string;
  rebuildState: string;
};
type Page = { sessions: Session[]; hasMore: boolean; serverTime: number };
const date = (iso: string) => new Date(iso).toLocaleDateString('ru-RU');
const time = (iso: string) => new Date(iso).toLocaleTimeString('ru-RU');
function duration(ms: string) {
  const s = Math.floor(Number(ms) / 1000);
  return [Math.floor(s / 3600), Math.floor(s / 60) % 60, s % 60]
    .map((x) => String(x).padStart(2, '0'))
    .join(':');
}
function status(s: Session, now: number) {
  if (s.endReason)
    return { menu: 'Выход в меню', restart: 'Перезапуск игры', final: 'Завершён' }[s.endReason];
  return s.closed || now - Date.parse(s.receivedAt) > 6000 ? 'Прерван' : 'В эфире';
}

export default function HistoryPage() {
  const [page, setPage] = useState(0);
  const [refresh, setRefresh] = useState(0);
  const [data, setData] = useState<Page>();
  const [error, setError] = useState('');
  useEffect(() => {
    let stopped = false;
    let timer: number;
    setData(undefined);
    async function read() {
      try {
        const result = await api<Page>('sessions?page=' + page);
        if (!stopped) {
          setData(result);
          setError('');
        }
      } catch (e) {
        if (!stopped) setError(message(e));
      }
      if (!stopped) timer = window.setTimeout(read, 5000);
    }
    void read();
    return () => {
      stopped = true;
      clearTimeout(timer);
    };
  }, [page, refresh]);
  return (
    <main className="dashboard">
      <div className="dash-head">
        <h1>История сеансов</h1>
        <button aria-label="Обновить историю" onClick={() => setRefresh((n) => n + 1)}>
          <RefreshCw />
          Обновить
        </button>
      </div>
      {error && <p role="alert">{error}</p>}
      {!data ? (
        !error && <p role="status">Загрузка сеансов…</p>
      ) : data.sessions.length === 0 ? (
        <section className="panel waiting">
          <div className="radar">
            <History size={36} />
          </div>
          <h2>Сеансов пока нет</h2>
          <p>Сеанс появится после первого игрового кадра InGame. Запустите демо на странице обзора.</p>
          <a href="#dashboard">Перейти к обзору</a>
        </section>
      ) : (
        <>
          <section className="panel session-list" aria-label="Игровые сеансы">
            <div className="session-grid session-labels">
              <span>Начало</span>
              <span>Источник</span>
              <span>В игре</span>
              <span>Состояние</span>
              <span>Графики</span>
            </div>
            {data.sessions.map((s) => {
              const query = new URLSearchParams({
                ref: s.ref,
                session: s.session,
                from: String(Date.parse(s.start)),
                to: String(Date.parse(s.end) + 1),
              });
              const label = status(s, data.serverTime);
              return (
                <a key={s.ref + '/' + s.session} href={'#dashboard?' + query} className="session-grid entry">
                  <span>
                    <strong>{date(s.start)}</strong>
                    <small>
                      {time(s.start)} – {date(s.start) === date(s.end) ? '' : date(s.end) + ' '}
                      {time(s.end)}
                    </small>
                  </span>
                  <span>
                    <strong>{s.name}</strong>
                    <small>
                      {sourceLabels[s.source]} · №{s.session} · {s.ref.slice(0, 8)}
                    </small>
                  </span>
                  <span className="session-total">{duration(s.playedMs)}</span>
                  <span className="session-state">
                    <span className={'signal' + (label === 'В эфире' ? ' receiving' : '')}>
                      <i />
                      {label}
                    </span>
                    {s.errors !== '0' && <small>Ошибки потока · {s.errors}</small>}
                    {['queued', 'running'].includes(s.rebuildState) && <small>Идёт пересчёт</small>}
                  </span>
                  <span className="open-session">
                    <LineChart size={18} />
                    Открыть
                  </span>
                </a>
              );
            })}
          </section>
          <div className="pager">
            <button aria-label="Предыдущая страница" disabled={!page} onClick={() => setPage(page - 1)}>
              <ChevronLeft />
            </button>
            Страница {page + 1}
            <button
              aria-label="Следующая страница"
              disabled={!data.hasMore}
              onClick={() => setPage(page + 1)}
            >
              <ChevronRight />
            </button>
          </div>
          <p className="footnote">Местное время · Время в игре исключает загрузки и разрывы связи</p>
        </>
      )}
    </main>
  );
}
