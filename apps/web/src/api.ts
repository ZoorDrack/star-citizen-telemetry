export async function api<T>(path: string, method = 'GET', data?: object): Promise<T> {
  const response = await fetch('/v1/' + path, {
    method,
    headers: data ? { 'Content-Type': 'application/json' } : {},
    body: data ? JSON.stringify(data) : undefined,
  });
  if (!response.ok) {
    const { code } = await response.json().catch(() => ({}));
    if (response.status === 401 && path !== 'login') location.reload();
    if (path.endsWith('/rebuild')) {
      if (response.status === 409) throw new Error('Пересчёт этого потока уже запущен.');
      if (response.status === 404) throw new Error('Поток недоступен.');
    }
    const messages: Record<number, string> = {
      400: 'Проверьте введённые данные.',
      401: 'Проверьте адрес почты и пароль.',
      403: code === 'invalid_key' ? 'Неверный ключ установки.' : 'Откройте сервер по адресу из RELAY_ORIGIN.',
      404: path.startsWith('pairings') ? 'Код неверен, уже использован или истёк.' : 'Устройство не найдено.',
      409: path.startsWith('simulator')
        ? 'Состояние генератора изменилось. Обновите страницу.'
        : 'Администратор уже создан. Обновите страницу для входа.',
      507: 'Достигнута квота хранения RAW.',
      429: 'Слишком много попыток. Повторите через минуту.',
    };
    throw new Error(messages[response.status] ?? 'Сервер недоступен. Повторите попытку.');
  }
  return response.status === 204 ? (undefined as T) : response.json();
}

export function message(error: unknown) {
  return error instanceof TypeError ? 'Нет связи с сервером.' : (error as Error).message;
}

export const sourceLabels = { game: 'Игра', demo: 'Демо', device: 'Устройство' };
