CREATE TABLE IF NOT EXISTS tickets (
    id          SERIAL PRIMARY KEY,
    title       VARCHAR(120) NOT NULL,
    description TEXT NOT NULL,
    priority    INT NOT NULL CHECK (priority BETWEEN 1 AND 3),
    status      VARCHAR(20) NOT NULL DEFAULT 'new'
                CHECK (status IN ('new', 'in_progress', 'done')),
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS ticket_events (
    id         SERIAL PRIMARY KEY,
    ticket_id  INT NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
    old_status VARCHAR(20),
    new_status VARCHAR(20) NOT NULL,
    changed_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

INSERT INTO tickets (title, description, priority, status) VALUES
('Не работает вход в систему', 'Пользователь не может войти под своей учётной записью', 1, 'new'),
('Медленно открывается отчёт', 'Страница отчёта загружается больше минуты', 2, 'in_progress'),
('Сломался принтер на 3 этаже', 'Принтер не отвечает, мигает оранжевым индикатором', 3, 'new'),
('Нет доступа к общей папке', 'Сотруднику нужен доступ к общей сетевой папке', 2, 'done'),
('Ошибка при загрузке файлов', 'Файлы больше 50 МБ не загружаются, сервер отдаёт ошибку', 1, 'new'),
('Требуется обновление ПО', 'На двух компьютерах устаревшая версия офисного пакета', 3, 'done');
