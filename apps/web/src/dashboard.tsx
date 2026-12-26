import { useEffect, useId, useRef, useState } from 'react';
import {
  Activity,
  ArrowDownToLine,
  RefreshCw,
  CalendarDays,
  ChartNoAxesCombined,
  ChevronDown,
  Cpu,
  Monitor,
  Play,
  Radio,
  Server,
  Square,
  Wifi,
} from 'lucide-react';
import * as charts from 'echarts/core';
import { LineChart } from 'echarts/charts';
import { GridComponent, TooltipComponent } from 'echarts/components';
import { CanvasRenderer } from 'echarts/renderers';
import { IntervalForm, selection, type Span } from './interval';
import { api, message, sourceLabels } from './api';

charts.use([LineChart, GridComponent, TooltipComponent, CanvasRenderer]);
type Stream = {
  ref: string;
  name: string;
  source: keyof typeof sourceLabels;
  simulator: boolean;
  startedAt: string;
  receivedAt: string;
  closed: boolean;
  batches: string;
  projected: string;
  errors: string;
  samples: string;
  bytes: string;
  version: number;
  rebuildState: string;
  rebuildPosition: string;
  rebuiltAt: string | null;
};
const metrics = {
  fps: ['Клиент', '#63e2fc', 'FPS'],
  srv: ['Сервер', '#aba0ff', 'FPS'],
  ping: ['Пинг', '#ffc27a', 'мс'],
  gpu_frame: ['GPU', '#aba0ff', 'мс'],
  frame: ['Кадр', '#66d8ff', 'мс'],
  cpu: ['CPU', '#76e6b8', '%'],
  gpu: ['GPU', '#78a8ff', '%'],
  cpu_temp: ['CPU', '#76e6b8', '°C'],
  gpu_temp: ['GPU', '#78a8ff', '°C'],
  loss: ['Потери', '#ff989c', '%'],
};
type Metric = keyof typeof metrics;
type Point = { time: number; gap: boolean } & Record<Metric, number | null>;
type View = {
  ref: string | null;
  simulator: string | null;
  points: Point[];
  streams: Stream[];
  serverTime: number;
  seconds: number;
  bucket: number;
  from: number | null;
  to: number | null;
  extent: { start: string | null; end: string | null } | null;
  decoderVersion: number;
};
const ranges: [number, string][] = [
  [60, '1 мин'],
  [300, '5 мин'],
  [900, '15 мин'],
  [3600, '1 час'],
];
const fmt = new Intl.NumberFormat('ru-RU', { maximumFractionDigits: 1 });
const format = (v: number | null | undefined) => (v == null ? '—' : fmt.format(v));
const clock = (ms: number) => new Date(ms).toLocaleTimeString('ru-RU');
const date = (value: string) =>
  new Date(value).toLocaleString('ru-RU', {
    day: '2-digit',
    month: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
  });
function useLive(ref: string, seconds: number, span?: Span) {
  const [view, setView] = useState<View>();
  const [online, setOnline] = useState(false);
  const [age, setAge] = useState(0);
  useEffect(() => {
    let disposed = false,
      ws: WebSocket,
      retry: number,
      updated = Date.now();
    const query = new URLSearchParams(
      span ? { from: String(span.from), to: String(span.to) } : { seconds: String(seconds) },
    );
    if (span?.session) query.set('session', span.session);
    if (ref) query.set('ref', ref);
    function update(data: View) {
      updated = Date.now();
      setAge(0);
      setView(data);
    }
    function connect() {
      ws = new WebSocket('wss://' + location.host + '/v1/dashboard/live?' + query);
      ws.onmessage = (event) => {
        if (!disposed) {
          update(JSON.parse(event.data));
          setOnline(true);
        }
      };
      ws.onclose = async (event) => {
        if (disposed) return;
        setOnline(false);
        if (event.code === 4401) {
          location.reload();
          return;
        }
        // HTTP snapshot also handles expired sessions during a failed upgrade.
        try {
          const saved = await api<View>('dashboard?' + query);
          if (!disposed) update(saved);
        } catch {
          /* keep last chart */
        }
        if (!disposed) retry = window.setTimeout(connect, 3000);
      };
    }
    connect();
    const timer = window.setInterval(() => setAge(Date.now() - updated), 1000);
    return () => {
      disposed = true;
      clearInterval(timer);
      clearTimeout(retry);
      ws.close();
    };
  }, [ref, seconds, span]);
  return { view, online, age };
}

function Chart({
  group,
  view,
  fields,
  title,
  percent = false,
}: {
  group: string;
  view: View;
  fields: Metric[];
  title: string;
  percent?: boolean;
}) {
  const node = useRef<HTMLDivElement>(null);
  const chart = useRef<charts.ECharts | null>(null);
  useEffect(() => {
    const instance = charts.init(node.current);
    instance.group = group;
    chart.current = instance;
    const observer = new ResizeObserver(() => instance.resize());
    observer.observe(node.current!);
    return () => {
      observer.disconnect();
      instance.dispose();
    };
  }, [group]);
  const key = fields.join(',');
  useEffect(() => {
    const points = view.points;
    const byTime = new Map(points.map((p) => [p.time, p]));
    const end = points.at(-1)?.time ?? 0;
    const fixed = view.from !== null;
    const count = fixed
      ? Math.ceil((view.to! - view.from!) / view.bucket)
      : points.length
        ? Math.min((view.seconds * 1000) / view.bucket, 1 + (end - points[0].time) / view.bucket)
        : 0;
    const start = view.from ?? end - (count - 1) * view.bucket;
    const times = Array.from({ length: count }, (_, i) => start + i * view.bucket);
    const multiDay =
      times.length && new Date(start).toDateString() !== new Date(times.at(-1)!).toDateString();
    const stamp = (t: number) =>
      (multiDay ? new Date(t).toLocaleDateString('ru-RU') + '\n' : '') +
      clock(t) +
      (view.bucket < 1000 ? '.' + String(t % 1000).padStart(3, '0') : '');
    const unit = metrics[fields[0]][2];
    chart.current?.setOption(
      {
        animation: false,
        grid: { left: 40, top: 14, right: 19, bottom: multiDay ? 44 : 27 },
        tooltip: {
          trigger: 'axis',
          renderMode: 'richText',
          confine: true,
          backgroundColor: '#102437',
          borderColor: '#355368',
          textStyle: { color: '#e0f3ff', fontSize: 12 },
          valueFormatter: (v: unknown) =>
            typeof v === 'number' && Number.isFinite(v) ? format(v) + ' ' + unit : '—',
        },
        xAxis: {
          type: 'category',
          boundaryGap: false,
          data: times.map(stamp),
          axisTick: { show: false },
          axisLine: { lineStyle: { color: '#294055' } },
          axisLabel: {
            color: '#89a4bd',
            interval: Math.max(0, Math.ceil(count / (node.current!.clientWidth < 410 ? 4 : 7)) - 1),
            hideOverlap: true,
            margin: 11,
            fontSize: 10,
          },
        },
        yAxis: {
          type: 'value',
          min: 0,
          max: percent ? 100 : undefined,
          interval: percent ? 25 : undefined,
          splitNumber: 4,
          axisLabel: { color: '#89a4bd', fontSize: 11 },
          splitLine: { lineStyle: { type: 'dashed', color: '#243748' } },
        },
        series: fields.map((field) => {
          const [name, color] = metrics[field];
          const data = times.map((t) => {
            const p = byTime.get(t);
            return !p || p.gap ? null : p[field];
          });
          return {
            name,
            type: 'line',
            data,
            // A one-second sensor poll may be isolated between 50 ms game buckets.
            showSymbol:
              count <= 2 || data.some((v, i) => v != null && data[i - 1] == null && data[i + 1] == null),
            // ECharts otherwise hides isolated points whose axis label was skipped.
            showAllSymbol: true,
            symbolSize: 6,
            connectNulls: false,
            itemStyle: { color },
            lineStyle: { width: 2 },
            areaStyle: {
              color: new charts.graphic.LinearGradient(0, 0, 0, 1, [
                { offset: 0, color: color + '40' },
                { offset: 1, color: color + '02' },
              ]),
            },
          };
        }),
      },
      true,
    );
  }, [view, key, percent]);
  const hasValues = view.points.some((p) => !p.gap && fields.some((field) => p[field] != null));
  return (
    <section className="panel graph">
      <div className="graph-title">
        <h2>{title}</h2>
        <div className="legend">
          {fields.map((field) => (
            <span key={field} className={'ink-' + field}>
              <i />
              {metrics[field][0]}
            </span>
          ))}
        </div>
      </div>
      <div className="plot" ref={node} role="img" aria-label={title} />
      {!hasValues && <span className="no-series">Нет измерений</span>}
    </section>
  );
}

function Rebuild({ stream, version }: { stream: Stream; version: number }) {
  const [pending, setPending] = useState(false);
  const [error, setError] = useState('');
  const active = ['running', 'queued'].includes(stream.rebuildState);
  async function start() {
    setPending(true);
    setError('');
    try {
      await api('streams/' + stream.ref + '/rebuild', 'POST');
    } catch (e) {
      setError(message(e));
    } finally {
      setPending(false);
    }
  }
  return (
    <section className="panel rebuild">
      <div>
        <strong>Обработка RAW · v{stream.version}</strong>
        <small aria-live="polite">
          {active
            ? 'Пересчёт · ' +
              stream.rebuildPosition +
              ' из ' +
              stream.batches +
              ' пакетов. Показаны прежние данные.'
            : stream.rebuildState === 'failed'
              ? 'Ошибка в пакете №' + stream.rebuildPosition + '. Сохранена предыдущая версия.'
              : stream.version < version
                ? 'Доступен декодер v' + version
                : stream.rebuiltAt
                  ? 'Пересчитано ' + date(stream.rebuiltAt)
                  : 'Пересчёт обновляет все сеансы потока. Исходные пакеты сохраняются.'}
        </small>
      </div>
      <button disabled={pending || active} onClick={start}>
        <RefreshCw size={16} />
        Пересчитать поток
      </button>
      {error && <p role="alert">{error}</p>}
    </section>
  );
}

export default function Dashboard() {
  const group = useId();
  useEffect(() => {
    charts.connect(group);
    return () => charts.disconnect(group);
  }, [group]);
  const [initial] = useState(selection);
  const [ref, setRef] = useState(initial.ref);
  const [span, setSpan] = useState<Span | undefined>(initial.span);
  const [editing, setEditing] = useState(!!initial.span);
  const [seconds, setSeconds] = useState(60);
  const { view, online, age } = useLive(ref, seconds, span);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const stream = view?.streams.find((s) => s.ref === view.ref);
  const extent = view?.extent;
  const all =
    extent?.start && extent.end
      ? { from: Date.parse(extent.start), to: Date.parse(extent.end) + 1 }
      : undefined;
  function changeStream(next: string) {
    setRef(next);
    setSpan(undefined);
    setEditing(false);
  }
  const live =
    stream && !stream.closed && view && view.serverTime + age - Date.parse(stream.receivedAt) < 5500;
  const pending = stream ? Number(stream.batches) - Number(stream.projected) - Number(stream.errors) : 0;
  const hardware = view?.points
    .filter((p) => !p.gap && (p.cpu != null || p.gpu != null || p.cpu_temp != null || p.gpu_temp != null))
    .at(-1);
  const last = view?.points.at(-1);
  const sample = (field: Metric) => format(last?.gap ? null : last?.[field]);
  async function toggle() {
    setBusy(true);
    setError('');
    try {
      const result = await api<{ ref: string }>('simulator/' + (view?.simulator ? 'stop' : 'start'), 'POST');
      changeStream(result.ref);
    } catch (e) {
      setError(message(e));
    } finally {
      setBusy(false);
    }
  }
  const control = (
    <button
      className={'start-demo' + (view?.simulator ? ' stop' : '')}
      onClick={toggle}
      disabled={!view || busy}
    >
      {view?.simulator ? (
        <>
          <Square size={16} />
          Остановить демо
        </>
      ) : (
        <>
          <Play size={16} />
          Запустить демо
        </>
      )}
    </button>
  );
  const cards: { key: Metric; label: string; icon: typeof Cpu; extra: string }[] = [
    { key: 'fps', label: 'Клиент', icon: Monitor, extra: sample('frame') + ' мс / кадр' },
    { key: 'srv', label: 'Сервер', icon: Server, extra: 'Частота сервера' },
    { key: 'ping', label: 'Задержка', icon: Wifi, extra: 'Потери ' + sample('loss') + ' %' },
    stream?.source === 'game'
      ? { key: 'gpu_frame', label: 'Время GPU', icon: Cpu, extra: 'На кадр' }
      : { key: 'gpu', label: 'Загрузка GPU', icon: Cpu, extra: 'CPU ' + sample('cpu') + ' %' },
  ];
  return (
    <main className="dashboard">
      <div className="dash-head">
        <div>
          <h1>Телеметрия</h1>
          <span className={'signal' + (live && online ? ' receiving' : '')}>
            <i />
            {span && online
              ? 'История'
              : !online
                ? 'Подключение…'
                : !stream
                  ? 'Нет потока'
                  : live
                    ? 'В эфире'
                    : stream.closed
                      ? 'Завершён'
                      : 'Нет связи с источником'}
          </span>
        </div>
        {stream && control}
      </div>
      {error && <p role="alert">{error}</p>}
      {!view ? (
        <p role="status">Подключаемся к серверу…</p>
      ) : !stream ? (
        <section className="panel waiting">
          <div className="radar">
            <ChartNoAxesCombined size={36} />
          </div>
          <h2>{ref ? 'Поток недоступен' : 'Первый поток телеметрии'}</h2>
          {ref && <a href="#dashboard">Вернуться к обзору</a>}
          <p>
            Включите отправку в меню «Relay Server» на игровом ПК. Для проверки без игры можно запустить
            симулятор на 15 минут.
          </p>
          {control}
          <a href="#devices">Управление устройствами</a>
        </section>
      ) : (
        <>
          <div className="dash-tools">
            <label className="streams">
              <Radio />
              <select aria-label="Поток" value={stream.ref} onChange={(e) => changeStream(e.target.value)}>
                <option value="">Следить за последним потоком</option>
                {view.streams.map((s) => (
                  <option value={s.ref} key={s.ref}>
                    {s.name} · {date(s.startedAt)} · {sourceLabels[s.source]}
                  </option>
                ))}
              </select>
              <ChevronDown />
            </label>
            <div className="range" aria-label="Интервал">
              {ranges.map(([n, label]) => (
                <button
                  key={n}
                  aria-pressed={!editing && !span && n === seconds}
                  onClick={() => {
                    setSeconds(n);
                    setSpan(undefined);
                    setEditing(false);
                  }}
                >
                  {label}
                </button>
              ))}
              <button
                disabled={!all}
                aria-pressed={editing}
                onClick={() => {
                  if (!span && all)
                    setSpan({ from: Math.max(all.from, all.to - seconds * 1000), to: all.to });
                  setEditing(true);
                  setRef(stream.ref);
                }}
              >
                <CalendarDays size={15} />
                Период
              </button>
            </div>
          </div>
          {editing && all && (
            <>
              <div className="scope">
                <span>
                  {span?.session ? 'Сеанс №' + span.session + ' · ' : ''}
                  {new Date((span ?? all).from).toLocaleString('ru-RU')} –{' '}
                  {new Date((span ?? all).to - 1).toLocaleString('ru-RU')}
                </span>
                {initial.span?.session && initial.ref === stream.ref && (
                  <button onClick={() => setSpan({ ...initial.span! })}>Весь сеанс</button>
                )}
                <button onClick={() => setSpan(all)}>Весь поток</button>
              </div>
              <IntervalForm key={JSON.stringify(span ?? stream.ref)} value={span ?? all} apply={setSpan} />
            </>
          )}
          {span && !view.points.length && <p role="status">За выбранный период нет измерений.</p>}
          <div className="summary">
            {cards.map(({ key, label, icon: Icon, extra }) => (
              <div className={'panel stat ink-' + key} key={key}>
                <div>
                  <Icon />
                  {label}
                </div>
                <strong>
                  {sample(key)} <em>{metrics[key][2]}</em>
                </strong>
                <small>{extra}</small>
              </div>
            ))}
          </div>
          {stream.source === 'game' &&
            (hardware ? (
              <div className="panel sensor-summary">
                <span>Датчики ПК · {clock(hardware.time)}</span>
                <span className="ink-cpu">
                  <b>CPU</b> {format(hardware.cpu)} % · {format(hardware.cpu_temp)} °C
                </span>
                <span className="ink-gpu">
                  <b>GPU</b> {format(hardware.gpu)} % · {format(hardware.gpu_temp)} °C
                </span>
              </div>
            ) : (
              <p className="sensor-note">
                За этот период нет показаний CPU и GPU. Передачу можно включить в Relay перед началом записи.
              </p>
            ))}
          <div className="graphs">
            <Chart group={group} view={view} fields={['fps', 'srv']} title="Частота кадров · FPS" />
            <Chart group={group} view={view} fields={['ping']} title="Задержка · мс" />
            {(hardware || stream.source !== 'game') && (
              <>
                <Chart group={group} view={view} fields={['cpu', 'gpu']} title="Загрузка · %" percent />
                <Chart group={group} view={view} fields={['cpu_temp', 'gpu_temp']} title="Температура · °C" />
              </>
            )}
            <Chart group={group} view={view} fields={['frame', 'gpu_frame']} title="Время кадра · мс" />
            <Chart group={group} view={view} fields={['loss']} title="Потери пакетов · %" />
          </div>
          <div className="panel archive">
            <div>
              <Activity /> RAW · {fmt.format(Number(stream.bytes) / 1024)} КиБ
            </div>
            <span>
              {format(Number(stream.batches))} пак. · {format(Number(stream.samples))} измер.
            </span>
            <span>
              В очереди {pending} · Ошибки {stream.errors}
            </span>
            {stream.closed ? (
              <a href={'/v1/archives/' + stream.ref} download>
                <ArrowDownToLine />
                Скачать RAW
              </a>
            ) : (
              <span>{live ? 'Запись идёт' : 'Поток не закрыт'}</span>
            )}
          </div>
          <Rebuild key={stream.ref} stream={stream} version={view.decoderVersion} />
          <p className="footnote">
            Среднее за {view.bucket < 1000 ? view.bucket + ' мс' : view.bucket / 1000 + ' с'} ·{' '}
            {last ? 'Последняя точка ' + clock(last.time) : 'Нет точек'} ·{' '}
            {stream.source === 'game' ? 'Кадры игры · Relay Desktop' : sourceLabels[stream.source]}
          </p>
        </>
      )}
    </main>
  );
}
