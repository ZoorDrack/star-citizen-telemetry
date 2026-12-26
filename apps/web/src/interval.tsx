import { useState } from 'react';
import { CalendarRange } from 'lucide-react';

export type Span = { from: number; to: number; session?: string };
export function selection() {
  const q = new URLSearchParams(location.hash.split('?')[1]);
  const ref = q.get('ref') ?? '';
  if (!/^[a-f0-9]{8}-[a-f0-9]{4}-4[a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/.test(ref)) return { ref: '' };
  const from = Number(q.get('from')),
    to = Number(q.get('to')),
    session = q.get('session') ?? '';
  if (
    q.has('from') &&
    Number.isSafeInteger(from) &&
    Number.isSafeInteger(to) &&
    from >= 0 &&
    to > from &&
    to <= 253402300800000
  )
    return { ref, span: { from, to, session: /^[1-9]\d{0,17}$/.test(session) ? session : undefined } };
  return { ref };
}

// datetime-local stores wall time. Use the offset at each endpoint, including DST.
function local(ms: number) {
  const date = new Date(ms);
  return new Date(ms - date.getTimezoneOffset() * 60000).toISOString().slice(0, 23);
}

export function IntervalForm({ value, apply }: { value: Span; apply: (span: Span) => void }) {
  const [first, setFirst] = useState(local(value.from));
  const [last, setLast] = useState(local(value.to - 1));
  const [invalid, setInvalid] = useState(false);
  function submit() {
    const from = Date.parse(first),
      to = Date.parse(last) + 1;
    if (!(from >= 0 && to > from && to <= 253402300800000)) {
      setInvalid(true);
      return;
    }
    setInvalid(false);
    apply({ from, to, session: value.session });
  }
  return (
    <form
      className="panel custom-range"
      onSubmit={(e) => {
        e.preventDefault();
        submit();
      }}
    >
      <label>
        От · местное время
        <input
          type="datetime-local"
          step="0.001"
          required
          value={first}
          onChange={(e) => setFirst(e.target.value)}
        />
      </label>
      <label>
        До · включительно
        <input
          type="datetime-local"
          step="0.001"
          required
          value={last}
          onChange={(e) => setLast(e.target.value)}
        />
      </label>
      <button type="submit" className="start-demo">
        <CalendarRange />
        Применить
      </button>
      {invalid && <p role="alert">Проверьте даты. Конец интервала должен быть не раньше начала.</p>}
    </form>
  );
}
