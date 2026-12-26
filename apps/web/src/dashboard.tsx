import { useEffect, useRef, useState } from 'react';
import {
  Activity,
  ArrowDownToLine,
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
import { api, message } from './api';

charts.use([LineChart, GridComponent, TooltipComponent, CanvasRenderer]);
type Stream = {
  ref: string;
  name: string;
  simulator: boolean;
  startedAt: string;
  receivedAt: string;
  closed: boolean;
  batches: string;
  projected: string;
  errors: string;
  samples: string;
  bytes: string;
};
const metrics = {
  fps: ['Клиент', '#63e2fc', 'FPS'],
  srv: ['Сервер', '#aba0ff', 'FPS'],
  ping: ['Пинг', '#ffc27a', 'мс'],
  frame: ['Время кадра', '#66d8ff', 'мс'],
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
function useLive(ref: string, seconds: number) {
  const [view, setView] = useState<View>();
  const [online, setOnline] = useState(false);
  const [age, setAge] = useState(0);
  useEffect(() => {
    let disposed = false,
      ws: WebSocket,
      retry: number,
      updated = Date.now();
    const query = new URLSearchParams({ seconds: String(seconds) });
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
  }, [ref, seconds]);
  return { view, online, age };
}

function Chart({
  view,
  fields,
  title,
  percent = false,
}: {
  view: View;
  fields: Metric[];
  title: string;
  percent?: boolean;
}) {
  const node = useRef<HTMLDivElement>(null);
  const chart = useRef<charts.ECharts | null>(null);
  useEffect(() => {
    const instance = charts.init(node.current);
    chart.current = instance;
    const observer = new ResizeObserver(() => instance.resize());
    observer.observe(node.current!);
    return () => {
      observer.disconnect();
      instance.dispose();
    };
  }, []);
  const key = fields.join(',');
  useEffect(() => {
    const points = view.points;
    const byTime = new Map(points.map((p) => [p.time, p]));
    const end = points.at(-1)?.time ?? 0;
    const count = points.length
      ? Math.min((view.seconds * 1000) / view.bucket, 1 + (end - points[0].time) / view.bucket)
      : 0;
    const times = Array.from({ length: count }, (_, i) => end - (count - i - 1) * view.bucket);
    const unit = metrics[fields[0]][2];
    chart.current?.setOption(
      {
        animation: false,
        grid: { left: 40, top: 14, right: 19, bottom: 27 },
        tooltip: {
          trigger: 'axis',
          renderMode: 'richText',
          confine: true,
          backgroundColor: '#102437',
          borderColor: '#355368',
          textStyle: { color: '#e0f3ff', fontSize: 12 },
          valueFormatter: (v: number) => format(v) + ' ' + unit,
        },
        xAxis: {
          type: 'category',
          boundaryGap: false,
          data: times.map(clock),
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
          return {
            name,
            type: 'line',
            data: times.map((t) => {
              const p = byTime.get(t);
              return !p || p.gap ? null : p[field];
            }),
            showSymbol: count <= 2,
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

export default function Dashboard() {
  const [ref, setRef] = useState('');
  const [seconds, setSeconds] = useState(60);
  const { view, online, age } = useLive(ref, seconds);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const stream = view?.streams.find((s) => s.ref === view.ref);
  const live =
    stream && !stream.closed && view && view.serverTime + age - Date.parse(stream.receivedAt) < 5500;
  const pending = stream ? Number(stream.batches) - Number(stream.projected) - Number(stream.errors) : 0;
  const last = view?.points.at(-1);
  const sample = (field: Metric) => format(last?.gap ? null : last?.[field]);
  async function toggle() {
    setBusy(true);
    setError('');
    try {
      const result = await api<{ ref: string }>('simulator/' + (view?.simulator ? 'stop' : 'start'), 'POST');
      setRef(result.ref);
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
  const cards = [
    { key: 'fps', label: 'Клиент', icon: Monitor, extra: sample('frame') + ' мс / кадр' },
    { key: 'srv', label: 'Сервер', icon: Server, extra: 'Частота сервера' },
    { key: 'ping', label: 'Задержка', icon: Wifi, extra: 'Потери ' + sample('loss') + ' %' },
    { key: 'gpu', label: 'Загрузка GPU', icon: Cpu, extra: 'CPU ' + sample('cpu') + ' %' },
  ] as const;
  return (
    <main className="dashboard">
      <div className="dash-head">
        <div>
          <h1>Телеметрия</h1>
          <span className={'signal' + (live && online ? ' receiving' : '')}>
            <i />
            {!online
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
          <h2>Первый поток телеметрии</h2>
          <p>
            Запустите симулятор на 15 минут. Он создаст тестовые кадры, запишет их в RAW и обновит графики без
            подключения к игре.
          </p>
          {control}
          <a href="#devices">Управление устройствами</a>
        </section>
      ) : (
        <>
          <div className="dash-tools">
            <label className="streams">
              <Radio />
              <select aria-label="Поток" value={stream.ref} onChange={(e) => setRef(e.target.value)}>
                <option value="">Следить за последним потоком</option>
                {view.streams.map((s) => (
                  <option value={s.ref} key={s.ref}>
                    {s.name} · {date(s.startedAt)}
                    {s.simulator ? ' · Демо' : ''}
                  </option>
                ))}
              </select>
              <ChevronDown />
            </label>
            <div className="range" aria-label="Интервал">
              {ranges.map(([n, label]) => (
                <button key={n} aria-pressed={n === seconds} onClick={() => setSeconds(n)}>
                  {label}
                </button>
              ))}
            </div>
          </div>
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
          <div className="graphs">
            <Chart view={view} fields={['fps', 'srv']} title="Частота кадров · FPS" />
            <Chart view={view} fields={['ping']} title="Задержка · мс" />
            <Chart view={view} fields={['cpu', 'gpu']} title="Загрузка · %" percent />
            <Chart view={view} fields={['cpu_temp', 'gpu_temp']} title="Температура · °C" />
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
          <p className="footnote">
            Среднее за {view.bucket / 1000} с · {last ? 'Последняя точка ' + clock(last.time) : 'Нет точек'} ·{' '}
            {stream.simulator ? 'Синтетические данные' : 'Тестовый источник'}
          </p>
        </>
      )}
    </main>
  );
}
