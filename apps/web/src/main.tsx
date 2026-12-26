import { api, message } from './api';
import { lazy, Suspense, useEffect, useState, type FormEvent } from 'react';
import { createRoot } from 'react-dom/client';
import {
  ArrowRight,
  History,
  LayoutDashboard,
  Check,
  ChevronRight,
  Eye,
  EyeOff,
  KeyRound,
  Link2,
  LockKeyhole,
  LogOut,
  Monitor,
  Pencil,
  Radio,
  RefreshCw,
  ShieldCheck,
  Unlink,
  X,
} from 'lucide-react';
import './screen.css';
import './dashboard.css';

type User = { name: string; email: string; role: 'admin' | 'user' };
type Session = { setupRequired: boolean; user: User | null };
type Device = {
  id: string;
  name: string;
  status: 'active' | 'pending' | 'expired' | 'revoked';
  createdAt: string;
};
type Pair = { id: string; name: string; code: string };
const statuses = {
  active: 'Привязано',
  pending: 'Ожидает ключ',
  expired: 'Код истёк',
  revoked: 'Доступ отозван',
};

function Mark() {
  return (
    <div className="brand">
      <svg width="37" height="36" viewBox="0 0 40 36" fill="none" aria-hidden="true">
        <path d="M3 32 19 4h14L17 32h-6L24 9h-2L9 32Z" fill="currentColor" />
        <path d="M25 20 32 32h6l-10-17Z" fill="currentColor" />
      </svg>
      RELAY
    </div>
  );
}

function Orbit() {
  return (
    <svg className="orbit" viewBox="-350 -350 700 700" fill="none" aria-hidden="true">
      <defs>
        <radialGradient id="glow" cx=".72" cy=".23" r=".74">
          <stop stopColor="#2f88aa" stopOpacity=".42" />
          <stop offset="1" stopColor="#071223" />
        </radialGradient>
        <linearGradient id="arc" x1="0" x2="1">
          <stop stopColor="#468bb5" />
          <stop offset="1" stopColor="#82edff" />
        </linearGradient>
      </defs>
      <g stroke="#34617b" strokeWidth=".75">
        <circle r="313" strokeDasharray="2 8" />
        <circle r="268" />
        <circle r="246" strokeDasharray="1 6" />
        <path d="M-334 0H334M0-334V334" strokeDasharray="2 6" />
      </g>
      <ellipse rx="319" ry="100" transform="rotate(-28)" stroke="#67c8ef" strokeOpacity=".55" />
      <g transform="rotate(22)">
        <circle r="185" fill="url(#glow)" stroke="url(#arc)" />
        <g stroke="#67c5f0" strokeOpacity=".34" strokeWidth=".8">
          {Array.from({ length: 14 }, (_, i) => (
            <ellipse key={i} ry="185" rx={185 * Math.sin((i * Math.PI) / 28)} />
          ))}
          {Array.from({ length: 25 }, (_, i) => {
            const a = ((i - 12) * Math.PI) / 26;
            return <path key={i} d={`M${-185 * Math.cos(a)} ${185 * Math.sin(a)}h${370 * Math.cos(a)}`} />;
          })}
        </g>
      </g>
      <g transform="rotate(-28)">
        <path d="M-319 0a319 100 0 0 0 638 0" stroke="url(#arc)" strokeWidth="1.6" />
        <g transform="translate(241 65)">
          <circle r="18" fill="#5df3ff" fillOpacity=".09" />
          <circle r="10" stroke="#84eaff" />
          <circle r="4" fill="#c4fcff" />
        </g>
      </g>
      <path d="M-268 0a268 268 0 0 1 76-187M-8 -268H8M0-276V-260" stroke="#97eefd" strokeWidth="2" />
      <circle cx="-268" r="4" fill="#86dfea" />
    </svg>
  );
}

function Login({ setup, reload }: { setup: boolean; reload: () => Promise<void> }) {
  const [busy, setBusy] = useState(false);
  const [visible, setVisible] = useState(false);
  const [error, setError] = useState('');
  async function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    setError('');
    setBusy(true);
    const fields = Object.fromEntries(new FormData(e.currentTarget));
    try {
      if (setup) await api('setup', 'POST', fields);
      await api('login', 'POST', { email: fields.email, password: fields.password });
      await reload();
    } catch (e) {
      setError(message(e));
    } finally {
      setBusy(false);
    }
  }
  return (
    <main className="intro">
      <div className="chart">
        <Orbit />
        <div className="chartTag">SC / TELEMETRY</div>
      </div>
      <form className="login" onSubmit={submit}>
        <div className="eyebrow">
          <ShieldCheck size={18} />
          {setup ? 'Первый запуск' : 'Relay Server'}
        </div>
        <h1>{setup ? 'Создание администратора' : 'Вход на сервер'}</h1>
        {setup && (
          <label>
            Имя
            <input name="name" autoComplete="name" placeholder="Имя администратора" maxLength={64} required />
          </label>
        )}
        <label>
          Электронная почта
          <input
            type="email"
            name="email"
            autoComplete="username"
            placeholder="pilot@example.com"
            maxLength={254}
            required
          />
        </label>
        <label>
          Пароль
          <span className="secret">
            <input
              type={visible ? 'text' : 'password'}
              name="password"
              autoComplete={setup ? 'new-password' : 'current-password'}
              minLength={12}
              maxLength={128}
              required
              placeholder={setup ? 'Минимум 12 символов' : 'Введите пароль'}
            />
            <button
              aria-label={visible ? 'Скрыть пароль' : 'Показать пароль'}
              type="button"
              onClick={() => setVisible(!visible)}
            >
              {visible ? <EyeOff /> : <Eye />}
            </button>
          </span>
        </label>
        {setup && (
          <label>
            Ключ установки
            <input
              type="password"
              name="setupKey"
              placeholder="RELAY_SETUP_KEY"
              autoComplete="off"
              required
            />
            <small>Скопируйте ключ из файла .env на сервере.</small>
          </label>
        )}
        {error && <p role="alert">{error}</p>}
        <button className="primary" disabled={busy}>
          {busy ? 'Подключение…' : setup ? 'Создать и войти' : 'Войти'}
          <ArrowRight />
        </button>
      </form>
    </main>
  );
}

function Devices({ user }: { user: User }) {
  const [items, setItems] = useState<Device[]>();
  const [code, setCode] = useState('');
  const [pair, setPair] = useState<Pair>();
  const [action, setAction] = useState<{ device: Device; revoke: boolean }>();
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState('');
  async function refresh() {
    const { devices } = await api<{ devices: Device[] }>('devices');
    setItems(devices);
  }
  const pending = items?.some((d) => d.status === 'pending');
  useEffect(() => {
    const load = () => refresh().catch((e) => setError(message(e)));
    load();
    const timer = window.setInterval(load, pending ? 5000 : 60000);
    return () => clearInterval(timer);
  }, [pending]);
  async function run(work: () => Promise<void>) {
    setError('');
    setNotice('');
    setBusy(true);
    try {
      await work();
    } catch (e) {
      setError(message(e));
    } finally {
      setBusy(false);
    }
  }
  function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const fields = Object.fromEntries(new FormData(e.currentTarget));
    void run(async () => {
      if (action) {
        const { device, revoke } = action;
        await api('devices/' + device.id, revoke ? 'DELETE' : 'PATCH', revoke ? undefined : fields);
        setNotice(revoke ? 'Доступ устройства отозван.' : 'Имя сохранено.');
        setAction(undefined);
      } else if (pair) {
        await api('pairings/approve', 'POST', { id: pair.id, code: pair.code });
        setPair(undefined);
        setCode('');
        setNotice('Привязка подтверждена. Устройство может получить ключ.');
      } else {
        const preview = await api<Pair>('pairings/preview', 'POST', { code });
        setPair({ ...preview, code });
        return;
      }
      await refresh();
    });
  }
  function cancel() {
    setPair(undefined);
    setAction(undefined);
    setError('');
    setNotice('');
  }
  return (
    <main className="workspace">
      <div className="eyebrow">
        <Radio size={18} /> Relay Server
      </div>
      <h1>Устройства</h1>
      <div className="columns">
        <section className="panel devices">
          <div className="panelTitle">
            <h2>Мои устройства</h2>
            <span className="count">{items?.length ?? '—'}</span>
            <button disabled={busy} aria-label="Обновить" title="Обновить" onClick={() => run(refresh)}>
              <RefreshCw />
            </button>
          </div>
          {items?.length ? (
            items.map((d) => (
              <div className="row" key={d.id}>
                <Monitor className="monitor" />
                <div className="expand">
                  <strong>{d.name}</strong>
                  <small className={d.status}>
                    {statuses[d.status]} · {new Date(d.createdAt).toLocaleDateString('ru')}
                  </small>
                </div>
                {['active', 'pending'].includes(d.status) && (
                  <>
                    <button
                      title="Переименовать"
                      aria-label={'Переименовать ' + d.name}
                      disabled={busy}
                      onClick={() => {
                        cancel();
                        setAction({ device: d, revoke: false });
                      }}
                    >
                      <Pencil />
                    </button>
                    <button
                      title="Отозвать доступ"
                      aria-label={'Отозвать доступ ' + d.name}
                      disabled={busy}
                      onClick={() => {
                        cancel();
                        setAction({ device: d, revoke: true });
                      }}
                    >
                      <Unlink />
                    </button>
                  </>
                )}
              </div>
            ))
          ) : (
            <div className="empty">
              <div className="radar">
                <Monitor size={38} />
              </div>
              <h2>{items ? 'Нет привязанных устройств' : 'Загрузка…'}</h2>
              <p>Подтвердите код устройства, чтобы оно появилось в списке.</p>
            </div>
          )}
        </section>
        <form className="panel control" onSubmit={submit}>
          {action ? (
            <>
              <h2>{action.revoke ? 'Отозвать доступ?' : 'Переименовать'}</h2>
              {action.revoke ? (
                <p>«{action.device.name}» потеряет доступ. Для подключения понадобится новый код.</p>
              ) : (
                <label>
                  Имя устройства
                  <input
                    key={action.device.id}
                    name="name"
                    defaultValue={action.device.name}
                    maxLength={64}
                    required
                  />
                </label>
              )}
              <button className={action.revoke ? 'danger' : 'primary'} disabled={busy}>
                {action.revoke ? 'Отозвать' : 'Сохранить'}
              </button>
            </>
          ) : pair ? (
            <>
              <h2>Подтвердите привязку</h2>
              <p>
                <b>{pair.name}</b>
                <br />
                {pair.code}
              </p>
              <p>
                Аккаунт {user.email}. Ключ предназначен только для записи. Подтверждайте только свои запросы.
                Передачу кадров игры нужно отдельно включить в Relay.
              </p>
              <button className="primary" disabled={busy}>
                <Check />
                Подтвердить
              </button>
            </>
          ) : (
            <>
              <h2>
                <Link2 />
                Привязать устройство
              </h2>
              <p>Введите код, который показан на устройстве. Код действует 5 минут.</p>
              <details>
                <summary>Где взять код?</summary>
                <p>
                  В Windows запустите Relay. Нажмите правой кнопкой на панели, выберите «Relay Server» и
                  укажите адрес этого сервера.
                </p>
                <code>{location.origin}</code>
                <p>
                  Нажмите «Получить код». После привязки нажмите «Начать отправку» в Relay. Для проверки без
                  игры выберите демо.
                </p>
                <p>Для проверки без Windows выполните в каталоге Relay на сервере</p>
                <code>docker compose exec api node src/pair-demo.ts</code>
              </details>
              <label>
                Код устройства
                <input
                  className="code"
                  placeholder="XXXXX-XXXXX"
                  value={code}
                  required
                  autoComplete="off"
                  onChange={(e) => {
                    const s = e.target.value
                      .toUpperCase()
                      .replace(/[^A-Z0-9]/g, '')
                      .slice(0, 10);
                    setCode(s.length > 5 ? s.slice(0, 5) + '-' + s.slice(5) : s);
                  }}
                />
              </label>
              <button className="primary" disabled={busy || code.length !== 11}>
                Проверить код
                <ChevronRight />
              </button>
            </>
          )}
          {(pair || action) && (
            <button type="button" className="cancel" onClick={cancel} disabled={busy}>
              <X />
              Отмена
            </button>
          )}
          {error && <p role="alert">{error}</p>}
          {notice && <p role="status">{notice}</p>}
          <small className="hint">
            <KeyRound />
            Ключ выдаётся устройству один раз.
          </small>
        </form>
      </div>
    </main>
  );
}

const HistoryPage = lazy(() => import('./history'));
const Dashboard = lazy(() => import('./dashboard'));
function App() {
  const [route, setRoute] = useState(location.hash);
  const showDevices = route === '#devices';
  const showHistory = route === '#sessions';
  useEffect(() => {
    const changed = () => setRoute(location.hash);
    window.addEventListener('hashchange', changed);
    return () => window.removeEventListener('hashchange', changed);
  }, []);
  const [session, setSession] = useState<Session>();
  const [error, setError] = useState('');
  async function reload() {
    setError('');
    setSession(await api<Session>('session'));
  }
  useEffect(() => {
    reload().catch((e) => setError(message(e)));
  }, []);
  const user = session?.user;
  async function logout() {
    try {
      await api('logout', 'POST');
      await reload();
    } catch (e) {
      setError(message(e));
    }
  }
  return (
    <>
      <header>
        <Mark />
        {user && (
          <nav>
            <a href="#dashboard" aria-current={!showDevices && !showHistory ? 'page' : undefined}>
              <LayoutDashboard size={17} />
              Обзор
            </a>
            <a href="#sessions" aria-current={showHistory ? 'page' : undefined}>
              <History size={17} /> Сеансы
            </a>
            <a href="#devices" aria-current={showDevices ? 'page' : undefined}>
              <Monitor size={17} />
              Устройства
            </a>
          </nav>
        )}
        {user ? (
          <div className="profile">
            <div>
              <strong>{user.name}</strong>
              <small>{user.role === 'admin' ? 'Администратор' : user.email}</small>
            </div>
            <button onClick={logout}>
              <LogOut />
              Выйти
            </button>
          </div>
        ) : (
          <span className="server">
            <LockKeyhole size={15} />
            {location.host}
          </span>
        )}
      </header>
      {error ? (
        <main>
          <p role="alert">{error}</p>
          <button onClick={() => location.reload()}>Обновить</button>
        </main>
      ) : user ? (
        showDevices ? (
          <Devices user={user} />
        ) : (
          <Suspense
            fallback={
              <main>
                <p>Загрузка графиков…</p>
              </main>
            }
          >
            {showHistory ? <HistoryPage /> : <Dashboard key={route} />}
          </Suspense>
        )
      ) : (
        session && <Login setup={session.setupRequired} reload={reload} />
      )}
    </>
  );
}

createRoot(document.getElementById('root')!).render(<App />);
