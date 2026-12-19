"""Нагрузочный прогон Стенографа на папке настоящих записей.

Запуск из папки программы:
    runtime\\python\\python.exe -B scripts\\load_test.py <папка> --limit 5
    runtime\\python\\python.exe -B scripts\\load_test.py <папка> [--limit N] [--out <папка отчёта>]

Начните с --limit 5: прогон долгий и грузит процессор, NPU и память, на это время
лучше не звонить. Ctrl+C останавливает аккуратно, отчёт по уже обработанному всё равно пишется.

Как устроено. Скрипт запускает то же ядро, что окно (core/main.py --core), и отдаёт файлы
командой import_files, как кнопка «Добавить файлы». Ядро получает свою временную папку
записей и свой LOCALAPPDATA: ваш список записей, настройки, ключи и счётчик расходов не
трогаются. Протокол не включается, микрофон и запись звука тоже. Исходные файлы только
читаются; файлы «только в облаке» не открываются и считаются пропуском.

Отчёт (files.csv, timeline.csv, summary.md) содержит только числа и коды, файлы названы
file_001, file_002… Его можно показывать кому угодно. Рядом лежит PRIVATE-paths-do-not-share.csv
с путями: он только для вас, никуда его не отправляйте. Временная папка с расшифровками
удаляется в конце (оставить: --keep-temp).
"""

import argparse
import csv
import ctypes
from ctypes import wintypes
import hashlib
import json
import os
from pathlib import Path
import platform
from queue import Empty, Queue
import shutil
import statistics
import subprocess
import sys
import tempfile
import threading
import time

ROOT = Path(__file__).resolve().parent.parent
CORE = ROOT / 'core'
sys.path.insert(0, str(CORE))

import psutil  # noqa: E402

from file_audio import CONTAINERS, EXTENSIONS, REPARSE, MediaError, hold_source, identify, local_attributes  # noqa: E402
from settings import load_settings, personal_settings  # noqa: E402

MB = 1024 * 1024
BATCH = 20  # Paths per import_files command.
TERMINAL = {'done', 'failed', 'stalled', 'skipped', 'interrupted', 'core_exit'}
STAGES = dict(loading='загружаем модели', speech='распознаём речь', speakers='разбираем голоса', done='готово')
OUTCOMES = dict(done='готово', failed='ошибка', stalled='брошен', skipped='пропуск', interrupted='прерван',
                core_exit='ядро завершилось')
CODES = dict(cloud='файл только в облаке', codec='файл не читается или повреждён', no_audio='в файле нет звука',
             format='формат не поддерживается', missing='файл пропал', unreadable='нет доступа к файлу',
             offline='файл только в облаке', managed_file='файл лежит в папке записи Стенографа',
             speakers='текст готов, голоса не разобраны', processing='сбой обработки', storage='сбой записи на диск',
             no_progress='нет движения дольше --stall-min', same='тот же файл уже был в прогоне',
             no_answer='ядро не отвечает дольше --stall-min', different_file='файл изменился',
             bad_arguments='путь не принят', busy='занято', internal='внутренняя ошибка ядра',
             unavailable='недоступно', not_file='не файл', bad_request='неверный запрос')
CODES['import'] = 'отказ импорта'


def minutes(seconds):
    return f'{seconds / 60:.0f} мин' if seconds >= 90 else f'{seconds:.0f} с'


def say(text):
    print(text, flush=True)


def digest(path):
    try:
        return hashlib.sha256(path.read_bytes()).hexdigest()
    except FileNotFoundError:
        return 'missing'


def skipped_folder(path):
    """Online-only folders and links are not entered: listing them may ask OneDrive for data."""
    try:
        attrs = local_attributes(path, strict=True)
    except MediaError:
        return True
    except OSError:
        return True
    return bool(attrs and attrs & REPARSE)


def find_media(folder, limit, skipped):
    found = []
    for top, dirs, files in os.walk(folder):
        kept = []
        for name in sorted(dirs, key=str.casefold):
            if skipped_folder(Path(top) / name):
                skipped.append(name)
            else:
                kept.append(name)
        dirs[:] = kept
        for name in sorted(files, key=str.casefold):
            if Path(name).suffix.lower() in EXTENSIONS:
                found.append(Path(top) / name)
                if limit and len(found) >= limit:
                    return found
    return found


def probe(path):
    """Container facts from headers only. Same file checks and FFmpeg limits as the core."""
    import av

    facts = {}
    try:
        source = identify(str(path))
    except MediaError as error:
        return error.code, facts
    facts['size_mb'] = round(source['size'] / MB, 2)
    try:
        with hold_source(source):
            with av.open(source['path'], options={'protocol_whitelist': 'file', 'format_whitelist': CONTAINERS}) as box:
                facts['container'] = box.format.name.split(',')[0]
                facts['kind'] = 'video' if box.streams.video else 'audio'
                if box.streams.audio:
                    facts['audio_codec'] = box.streams.audio[0].codec_context.name
                if box.duration:
                    facts['duration_s'] = round(box.duration / 1_000_000, 1)
    except MediaError as error:
        return error.code, facts
    except Exception as error:  # The core gives its own verdict on this file.
        facts['probe_error'] = type(error).__name__
    return None, facts


class Item(ctypes.Structure):
    _fields_ = [('name', ctypes.c_wchar_p), ('status', wintypes.DWORD), ('value', ctypes.c_double)]


class Npu:
    """NPU load from the Windows "GPU Engine" counters with engtype_neural. None if Windows has none."""

    def __init__(self):
        self.pdh = ctypes.WinDLL('pdh')
        self.pdh.PdhOpenQueryW.restype = self.pdh.PdhAddEnglishCounterW.restype = ctypes.c_long
        self.pdh.PdhCollectQueryData.restype = self.pdh.PdhGetFormattedCounterArrayW.restype = ctypes.c_long
        self.query, self.counter = ctypes.c_void_p(), ctypes.c_void_p()
        if (self.pdh.PdhOpenQueryW(None, None, ctypes.byref(self.query))
                or self.pdh.PdhAddEnglishCounterW(self.query, r'\GPU Engine(*)\Utilization Percentage',
                                                  None, ctypes.byref(self.counter))):
            raise OSError('pdh')
        self.pdh.PdhCollectQueryData(self.query)
        self.seen = False

    def read(self, pids):
        if self.pdh.PdhCollectQueryData(self.query):
            return None, None
        size, count = wintypes.DWORD(0), wintypes.DWORD(0)
        flags = 0x200 | 0x8000  # Double, no cap at 100.
        self.pdh.PdhGetFormattedCounterArrayW(self.counter, flags, ctypes.byref(size), ctypes.byref(count), None)
        if not size.value:
            return None, None
        buffer = (ctypes.c_byte * size.value)()
        if self.pdh.PdhGetFormattedCounterArrayW(self.counter, flags, ctypes.byref(size), ctypes.byref(count), buffer):
            return None, None
        items = ctypes.cast(buffer, ctypes.POINTER(Item * count.value)).contents
        engines, ours = {}, {}
        for item in items:
            name = item.name or ''
            if not name.lower().endswith('engtype_neural') or item.status not in (0, 1):
                continue
            if not 0 <= item.value <= 200:  # Windows sometimes returns garbage.
                continue
            self.seen = True
            parts = name.split('_')
            engine = '_'.join(parts[2:])  # Drop pid_<n>.
            engines[engine] = engines.get(engine, 0.0) + item.value
            if len(parts) > 1 and parts[1].isdecimal() and int(parts[1]) in pids:
                ours[engine] = ours.get(engine, 0.0) + item.value
        if not engines:
            return None, None
        return round(max(engines.values()), 1), round(max(ours.values(), default=0.0), 1)

    def close(self):
        self.pdh.PdhCloseQuery(self.query)


class Core:
    """The core as the window runs it: JSON lines over stdin and stdout."""

    def __init__(self, settings_path, local, log):
        env = {**os.environ, 'LOCALAPPDATA': str(local), 'TEMP': str(local / 'tmp'), 'TMP': str(local / 'tmp')}
        (local / 'tmp').mkdir(parents=True, exist_ok=True)
        flags = subprocess.CREATE_NEW_PROCESS_GROUP if os.name == 'nt' else 0  # Ctrl+C stays with us.
        self.log = log.open('wb')
        self.process = subprocess.Popen([sys.executable, '-B', str(CORE / 'main.py'), '--core', '--settings', str(settings_path)],
                                        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self.log,
                                        cwd=str(CORE), env=env, creationflags=flags)
        self.messages = Queue()
        self.next_id = 0
        threading.Thread(target=self.read, name='core output', daemon=True).start()

    def read(self):
        for line in self.process.stdout:
            try:
                self.messages.put((time.monotonic(), json.loads(line)))
            except ValueError:
                pass
        self.messages.put(None)

    def send(self, command, **args):
        self.next_id += 1
        line = json.dumps(dict(id=self.next_id, command=command, args=args), ensure_ascii=False) + '\n'
        self.process.stdin.write(line.encode())
        self.process.stdin.flush()
        return self.next_id

    def close(self, wait=60):
        """Closed input means: save and exit. Then the job object takes the file process with it."""
        try:
            self.process.stdin.close()
        except OSError:
            pass
        try:
            self.process.wait(wait)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait(10)
        self.log.close()


class Monitor(threading.Thread):
    """Samples memory, CPU and NPU of the core and its children."""

    def __init__(self, pid, every, started):
        super().__init__(name='monitor', daemon=True)
        self.root = psutil.Process(pid)
        self.every, self.started = every, started
        self.known = {}
        self.rows = []
        self.peak_tree = self.peak_core = self.peak_private = 0
        self.file_peak = 0
        self.queue = (0, 0, 0, 0)
        self.stop = threading.Event()
        self.lock = threading.Lock()
        try:
            self.npu = Npu() if os.name == 'nt' else None
        except OSError:
            self.npu = None
        psutil.cpu_percent(None)

    def run(self):
        while not self.stop.wait(self.every):
            try:
                self.sample()
            except psutil.Error:
                pass

    def sample(self):
        processes = [self.root] + self.root.children(recursive=True)
        pids = {process.pid for process in processes}
        core_rss = tree_rss = tree_private = 0
        cpu_tree = 0.0
        for process in processes:
            known = self.known.setdefault(process.pid, process)
            try:
                info = known.memory_info()
                cpu = known.cpu_percent(None)
            except psutil.Error:
                continue
            tree_rss += info.rss
            tree_private += getattr(info, 'private', 0)
            cpu_tree += cpu
            if process.pid == self.root.pid:
                core_rss = info.rss
        for pid in list(self.known):
            if pid not in pids:
                del self.known[pid]
        npu, npu_ours = self.npu.read(pids) if self.npu else (None, None)
        with self.lock:
            self.peak_tree = max(self.peak_tree, tree_rss)
            self.peak_core = max(self.peak_core, core_rss)
            self.peak_private = max(self.peak_private, tree_private)
            self.file_peak = max(self.file_peak, tree_rss)
            waiting, running, done, failed = self.queue
            self.rows.append(dict(
                t_s=round(time.monotonic() - self.started, 1), waiting=waiting, running=running, done=done, failed=failed,
                processes=len(processes), core_rss_mb=round(core_rss / MB), tree_rss_mb=round(tree_rss / MB),
                tree_private_mb=round(tree_private / MB), cpu_system_pct=psutil.cpu_percent(None),
                cpu_tree_pct=round(cpu_tree / psutil.cpu_count(), 1), npu_pct=npu, npu_ours_pct=npu_ours))

    def close(self):
        if self.npu:
            self.npu.close()

    def take_file_peak(self):
        with self.lock:
            peak, self.file_peak = self.file_peak, 0
            return peak

    def core_rss(self):
        try:
            return self.root.memory_info().rss
        except psutil.Error:
            return None


def share(utterances):
    """Seconds of parts the model left empty, and of parts marked incomplete, against all part seconds."""
    total = empty = partial = 0.0
    for utterance in utterances:
        for part in utterance.get('parts', []):
            length = max(0.0, float(part.get('end') or part.get('start') or 0) - float(part.get('start') or 0))
            total += length
            if not str(part.get('text') or '').strip():
                empty += length
            if part.get('incomplete'):
                partial += length
    if total <= 0:
        return None, None
    return round(empty / total, 4), round(partial / total, 4)


class Run:
    def __init__(self, args):
        self.args = args
        self.started = time.monotonic()
        self.files = []  # Rows of the report, in the order found.
        self.by_call = {}
        self.by_path = {}
        self.pending = {}  # Reply id -> handler.
        self.opening = self.opening_since = None
        self.last_message = time.monotonic()
        self.core = self.monitor = None
        self.to_open = []
        self.early = {}  # Call -> [(time, job)] seen before the import reply named the call.
        self.core_exit = None
        self.interrupted = False
        self.last_line = 0.0
        self.settings_same = None  # Known at the end.
        self.saved = 0, time.monotonic()  # Finished files in the last report, and when.

    # Preparation.

    def prepare(self, temp):
        program = ROOT / 'settings.json'
        settings = load_settings(program, personal_settings())
        own = {key: value for key, value in settings.items() if key not in ('own_recordings', 'keep_sound_days')}
        own['recordings'] = str(temp / 'recordings')
        own['python'] = sys.executable
        path = temp / 'settings.json'
        path.write_text(json.dumps(own, default=os.fspath, ensure_ascii=False, indent=2), encoding='utf-8')
        device = str(settings.get('encoder_device')).upper()
        self.encoder_device = device if device in ('AUTO', 'NPU', 'CPU', 'GPU') else 'другое'
        self.speakers_model = bool(settings.get('diarization_models'))
        return path

    def collect(self):
        self.skipped_folders = []
        if skipped_folder(self.args.folder):
            raise SystemExit('Эта папка только в облаке или это ссылка. Укажите обычную папку на этом компьютере.')
        found = find_media(self.args.folder, self.args.limit, self.skipped_folders)
        for number, path in enumerate(found, 1):
            row = dict(id=f'file_{number:03d}', ext=path.suffix.lower(), outcome='', error_code='')
            row['_path'] = path
            self.files.append(row)
        return found

    # Messages from the core.

    def handle(self, message, now):
        self.last_message = now
        kind = message.get('type')
        if kind == 'reply':
            handler = self.pending.pop(message.get('id'), None)
            if handler:
                handler(message, now)
        elif kind == 'file_jobs':
            for job in message.get('file_jobs') or []:
                if job.get('call') in self.by_call:
                    self.job(job, now)
                else:
                    self.early.setdefault(job.get('call'), []).append((now, job))
        elif kind == 'session_started':
            session = message.get('session') or {}
            row = self.by_call.get(session.get('id'))
            if row is not None and self.opening == session.get('id'):
                self.opening = self.opening_since = None
                row['unrecognized_share'], row['incomplete_share'] = share(session.get('utterances') or [])
                row['utterances'] = len(session.get('utterances') or [])
                row['speakers'] = len(session.get('speakers') or [])
                self.open_next()

    def imported(self, rows, message, now):
        if not message.get('ok'):
            for row in rows:
                self.finish(row, 'skipped', (message.get('error') or {}).get('code', 'import'))
            return
        for result in message.get('files') or []:
            row = self.by_path.get(result.get('path'))
            if row is None:
                continue
            if result.get('error'):
                self.finish(row, 'skipped', result['error'].get('code', 'import'))
            elif result.get('call'):
                row['_call'] = result['call']
                row['_queued'] = self.early[result['call']][0][0] if result['call'] in self.early else now
                self.by_call[result['call']] = row
                for at, job in self.early.pop(result['call'], []):
                    self.job(job, at)
            else:
                self.finish(row, 'skipped', 'same')

    def job(self, job, now):
        row = self.by_call.get(job.get('call'))
        if row is None or row['outcome'] in TERMINAL:
            return
        state, stage = job.get('state'), job.get('stage')
        row['_state'], row['_stage'] = state, stage
        if job.get('duration_s'):
            row['duration_s'] = round(job['duration_s'], 1)
        progress = (job.get('processed_s'), stage, job.get('progress'))
        if progress != row.get('_progress'):
            row['_progress'], row['_moved'] = progress, now
        if state == 'running':
            if '_running' not in row:
                row['_running'] = row['_moved'] = now
                self.monitor.take_file_peak()
            stages = row.setdefault('_stages', {})
            stages.setdefault(stage, now)
        elif state in ('done', 'failed'):
            row.setdefault('_running', now)
            error = (job.get('error') or {}).get('code', '')
            self.finish(row, state, error, now)
            if state == 'done' and stage == 'done':
                self.to_open.append(row['_call'])
                self.open_next()

    def open_next(self):
        """One finished file at a time: its text is counted, never kept."""
        if self.opening is None and self.to_open:
            self.opening = self.to_open.pop(0)
            self.opening_since = time.monotonic()

            def opened(reply, now):
                if not reply.get('ok'):
                    self.opening = self.opening_since = None
                    self.open_next()
            self.pending[self.core.send('open_call', call=self.opening)] = opened

    def finish(self, row, outcome, code='', now=None):
        if row['outcome'] in TERMINAL:
            return
        now = now or time.monotonic()
        row['outcome'] = outcome
        row['error_code'] = (code if code in CODES else 'other') if code else ''  # Codes only, never messages.
        if '_running' in row:
            row['processing_s'] = round(now - row['_running'], 1)
            if row.get('_queued'):
                row['wait_s'] = round(row['_running'] - row['_queued'], 1)
            stages = sorted((at, name) for name, at in row.get('_stages', {}).items())
            for (at, name), following in zip(stages, stages[1:] + [(now, None)]):
                if name in ('loading', 'speech', 'speakers'):
                    row[f'{name}_s'] = round(following[0] - at, 1)
            if outcome == 'done' and row.get('duration_s') and row['processing_s'] > 0:
                row['realtime_x'] = round(row['duration_s'] / row['processing_s'], 2)
            if row.get('speech_s') and row.get('duration_s'):
                row['speech_realtime_x'] = round(row['duration_s'] / row['speech_s'], 2)
            peak = self.monitor.take_file_peak() if self.monitor else 0
            row['peak_tree_rss_mb'] = round(peak / MB) if peak else ''
            rss = self.monitor.core_rss() if self.monitor else None
            row['core_rss_after_mb'] = round(rss / MB) if rss else ''
        line = f'{row["id"]}: {OUTCOMES[outcome]}'
        if outcome == 'done' and row.get('processing_s') is not None:
            line += f' за {minutes(row["processing_s"])}'
            if row.get('duration_s'):
                line += f' (звук {minutes(row["duration_s"])}, {row.get("realtime_x", "?")}× реального времени)'
        if row['error_code']:
            line += f' — {row["error_code"]}: {CODES.get(row["error_code"], "см. код")}'
        say(line)
        self.show(force=True)

    def forecast(self):
        """Remaining wall time from finished files: a fixed start plus work seconds per audio second."""
        done = [row for row in self.files if row['outcome'] == 'done' and row.get('duration_s') and row.get('processing_s')]
        left = [row for row in self.files if row['outcome'] not in TERMINAL]
        if not left:
            return 'осталось 0'
        if not done:
            return 'прогноз появится после первого готового файла'
        audio = sum(row['duration_s'] for row in done)
        start = statistics.fmean(row.get('loading_s') or 0 for row in done)
        pace = max(0.0, (sum(row['processing_s'] for row in done) - start * len(done)) / audio)
        typical = audio / len(done)
        now = time.monotonic()
        seconds = 0.0
        for row in left:
            expected = start + (row.get('duration_s') or typical) * pace
            if row.get('_state') == 'running' and '_running' in row:
                expected = max(0.0, expected - (now - row['_running']))
            seconds += expected
        unknown = sum(not row.get('duration_s') for row in left)
        return f'осталось примерно {minutes(seconds)}' + (f' (у {unknown} файлов длина неизвестна)' if unknown else '')

    # Console.

    def counts(self):
        states = [row.get('_state') for row in self.files if row['outcome'] not in TERMINAL and '_call' in row]
        done = sum(row['outcome'] == 'done' for row in self.files)
        bad = sum(row['outcome'] in ('failed', 'stalled', 'core_exit') for row in self.files)
        return states.count('waiting'), states.count('running'), done, bad

    def show(self, force=False):
        now = time.monotonic()
        if not force and now - self.last_line < 10:
            return
        self.last_line = now
        waiting, running, done, bad = self.counts()
        if self.monitor:
            self.monitor.queue = (waiting, running, done, bad)
        finished = sum(row['outcome'] in TERMINAL for row in self.files)
        current = next((row for row in self.files if row.get('_state') == 'running' and row['outcome'] not in TERMINAL), None)
        where = ''
        if current:
            processed, stage, percent = current.get('_progress') or (None, None, None)
            where = f' | сейчас {current["id"]}: {STAGES.get(stage, stage or "?")}'
            if stage == 'speech' and processed is not None:
                where += f' {processed:.0f} из {current.get("duration_s") or "?"} с'
            elif stage == 'speakers' and percent is not None:
                where += f' {percent:.0f} %'
        say(f'[{(now - self.started) / 60:6.1f} мин] обработано {finished}/{len(self.files)}: готово {done}, ошибок {bad},'
            f' в очереди {waiting}{where} | {self.forecast()}')

    # The run.

    def go(self):
        args = self.args
        out = args.out
        out.mkdir(parents=True, exist_ok=True)
        personal = personal_settings()
        before = digest(personal)
        say('Ищем файлы…')
        self.collect()
        say(f'Найдено файлов: {len(self.files)}. Отчёт: {out}')
        if not self.files:
            return 1
        self.write_paths(out)
        temp = Path(tempfile.mkdtemp(prefix='handy-steno-load-'))
        try:
            try:
                say('Запускаем ядро Стенографа с временной папкой записей…')
                self.core = Core(self.prepare(temp), temp / 'local', temp / 'core-stderr.log')
                self.monitor = Monitor(self.core.process.pid, args.sample_s, self.started)
                self.monitor.start()
                self.loop()
            except KeyboardInterrupt:
                self.interrupted = True
                say('Останавливаем по Ctrl+C, отчёт по обработанному будет записан…')
            finally:
                self.shut_down()
                for row in self.files:
                    if row['outcome'] not in TERMINAL:
                        self.finish(row, 'core_exit' if self.core_exit is not None and not self.interrupted else 'interrupted')
                self.settings_same = digest(personal) == before
                say('Пишем отчёт…')
                self.write_report(out)
        finally:
            self.clean(temp)
        say(f'Готово. Сводка: {out / "summary.md"}')
        return 0

    def save_so_far(self):
        """A killed run must not lose what it has measured."""
        finished = sum(row['outcome'] in TERMINAL for row in self.files)
        now = time.monotonic()
        if finished == self.saved[0] or now - self.saved[1] < 30:
            return
        self.saved = finished, now
        try:
            self.write_report(self.args.out)
        except OSError:
            pass  # Open in Excel, for example. The next save or the final report will do.

    def shut_down(self):
        if self.core is not None:
            say('Закрываем ядро…')
            for _ in range(3):  # A second Ctrl+C must not leave the core running.
                try:
                    self.core.close()
                    break
                except KeyboardInterrupt:
                    self.core.process.kill()
        if self.monitor is not None:
            self.monitor.stop.set()
            self.monitor.join(5)
            self.monitor.close()

    def clean(self, temp):
        """The temporary folder holds transcripts of real recordings: it must not stay behind silently."""
        if self.args.keep_temp:
            say(f'Временная папка оставлена (в ней расшифровки, никуда не отправляйте): {temp}')
            return
        for _ in range(10):
            shutil.rmtree(temp, ignore_errors=True)
            if not temp.exists():
                return
            time.sleep(1)  # Windows may still hold files of the exiting processes.
        say(f'ВНИМАНИЕ: не удалось удалить временную папку с расшифровками, удалите её сами: {temp}')

    def loop(self):
        queued = []
        for number, row in enumerate(self.files, 1):
            say(f'Проверяем файл {row["id"]} ({number}/{len(self.files)}): доступен ли и что внутри…')
            code, facts = probe(row['_path'])
            row.update(facts)
            if code == 'offline':
                self.finish(row, 'skipped', 'cloud')
            elif code:
                self.finish(row, 'skipped', code)
            else:
                queued.append(row)
        for start in range(0, len(queued), BATCH):
            rows = queued[start:start + BATCH]
            for row in rows:
                self.by_path[str(row['_path'])] = row
            self.pending[self.core.send('import_files', paths=[str(row['_path']) for row in rows])] = (
                lambda message, now, rows=rows: self.imported(rows, message, now))
        say(f'Отдали ядру {len(queued)} файлов (как кнопка «Добавить файлы»). Ядро распознаёт их по одному;'
            f' состояние раз в 10 секунд и после каждого файла.')
        self.last_message = time.monotonic()
        stall = self.args.stall_min * 60
        while True:
            try:
                item = self.core.messages.get(timeout=1)
            except Empty:
                item = ...
            while item is not ...:
                if item is None:
                    try:
                        self.core_exit = self.core.process.wait(30)
                    except subprocess.TimeoutExpired:
                        self.core_exit = 'нет'
                    say(f'Ядро закрыло канал (код выхода {self.core_exit}).')
                    return
                self.handle(item[1], item[0])
                try:
                    item = self.core.messages.get_nowait()
                except Empty:
                    item = ...
            now = time.monotonic()
            running = False
            for row in self.files:
                if row.get('_state') == 'running' and row['outcome'] not in TERMINAL:
                    running = True
                    if now - row.get('_moved', now) > stall:
                        self.pending[self.core.send('pause_file', call=row['_call'])] = lambda reply, now: None
                        self.finish(row, 'stalled', 'no_progress')
            if self.opening is not None and now - self.opening_since > 120:
                self.opening = self.opening_since = None  # The share stays empty for that file.
                self.open_next()
            if not running and now - self.last_message > stall:
                say('Ядро давно молчит, заканчиваем прогон.')
                for row in self.files:
                    if row['outcome'] not in TERMINAL:
                        self.finish(row, 'stalled', 'no_answer')
                return
            self.show()
            self.save_so_far()
            if all(row['outcome'] in TERMINAL for row in self.files) and not self.pending and self.opening is None and not self.to_open:
                return

    # Report.

    def write_paths(self, out):
        with (out / 'PRIVATE-paths-do-not-share.csv').open('w', encoding='utf-8-sig', newline='') as file:
            writer = csv.writer(file)
            writer.writerow(['# Только для вас: пути к файлам. Никуда не отправлять и не показывать облачным моделям.'])
            writer.writerow(['id', 'path'])
            for row in self.files:
                writer.writerow([row['id'], str(row['_path'])])

    COLUMNS = ['id', 'ext', 'container', 'audio_codec', 'kind', 'size_mb', 'duration_s', 'outcome', 'error_code',
               'wait_s', 'processing_s', 'loading_s', 'speech_s', 'speakers_s', 'realtime_x', 'speech_realtime_x',
               'peak_tree_rss_mb', 'core_rss_after_mb', 'unrecognized_share', 'incomplete_share', 'utterances',
               'speakers', 'probe_error']

    def write_report(self, out):
        with (out / 'files.csv').open('w', encoding='utf-8', newline='') as file:
            writer = csv.DictWriter(file, self.COLUMNS, extrasaction='ignore')
            writer.writeheader()
            for row in self.files:
                writer.writerow({key: value for key, value in row.items() if not key.startswith('_')})
        timeline = list(self.monitor.rows)
        if timeline:
            with (out / 'timeline.csv').open('w', encoding='utf-8', newline='') as file:
                writer = csv.DictWriter(file, list(timeline[0]))
                writer.writeheader()
                writer.writerows(timeline)
        (out / 'summary.md').write_text(self.summary(timeline), encoding='utf-8')

    def summary(self, timeline):
        rows = self.files
        done = [row for row in rows if row['outcome'] == 'done']
        outcomes = {}
        for row in rows:
            key = (row['outcome'] or 'ещё не готов') + (f' ({row["error_code"]})' if row['error_code'] else '')
            outcomes[key] = outcomes.get(key, 0) + 1

        def numbers(key, source=done):
            return [row[key] for row in source if isinstance(row.get(key), (int, float))]

        def mean(values, digits=2):
            return round(statistics.fmean(values), digits) if values else 'нет данных'

        audio = sum(numbers('duration_s'))
        work = sum(numbers('processing_s'))
        order = sorted((row for row in rows if isinstance(row.get('core_rss_after_mb'), int)), key=lambda row: row['_running'])
        growth = [row['core_rss_after_mb'] for row in order]
        npu = [item['npu_pct'] for item in timeline if item['npu_pct'] is not None]
        npu_ours = [item['npu_ours_pct'] for item in timeline if item['npu_ours_pct'] is not None]
        cpu = [item['cpu_system_pct'] for item in timeline]
        cpu_tree = [item['cpu_tree_pct'] for item in timeline]
        wall = time.monotonic() - self.started
        # Two files overlap in the queue, so the speed of the whole queue needs the time between its first start and last end.
        spans = [(row['_running'], row['_running'] + row['processing_s']) for row in done if row.get('processing_s')]
        busy = max(end for _, end in spans) - min(start for start, _ in spans) if spans else 0
        lines = [
            '# Нагрузочный прогон Стенографа',
            '',
            'Только числа и коды, без путей, имён и текстов. Файлы названы по номерам.',
            '',
            '## Прогон',
            f'- Длительность прогона: {wall / 60:.1f} мин' + (' (прерван Ctrl+C)' if self.interrupted else '')
            + (' (промежуточный отчёт, прогон ещё шёл)' if self.settings_same is None else ''),
            f'- Ядро завершилось само: код {self.core_exit}' if self.core_exit is not None else '- Ядро само не завершалось',
            f'- Файлов: {len(rows)}; не открытых папок (только в облаке или ссылки): {len(self.skipped_folders)}',
        ]
        lines += [f'  - {key}: {value}' for key, value in sorted(outcomes.items())]
        lines += [
            f'- Звука в готовых файлах: {audio / 60:.1f} мин, от начала первого до конца последнего: {busy / 60:.1f} мин',
            f'- Общая скорость очереди: {round(audio / busy, 2) if busy else "нет данных"}× реального времени',
            f'- Быстрее реального времени, в среднем по файлам: {mean(numbers("realtime_x"))}×'
            f' (по сумме времени файлов, они перекрываются: {round(audio / work, 2) if work else "нет данных"}×), только этап речи: {mean(numbers("speech_realtime_x"))}×',
            f'- Ожидание в очереди, в среднем: {mean(numbers("wait_s", rows), 1)} с;'
            f' загрузка моделей: {mean(numbers("loading_s", rows), 1)} с; разбор голосов: {mean(numbers("speakers_s", rows), 1)} с',
            f'- Нераспознанное (пустой текст модели), доля времени реплик, в среднем: {mean(numbers("unrecognized_share"), 4)};'
            f' помечено неполным: {mean(numbers("incomplete_share"), 4)}',
            '',
            '## Компьютер',
            f'- Память ядра с дочерними процессами, пик: {round(self.monitor.peak_tree / MB)} МБ;'
            f' самого ядра, пик: {round(self.monitor.peak_core / MB)} МБ; личной памяти дерева, пик: {round(self.monitor.peak_private / MB)} МБ'
            f' (сумма RSS учитывает общие библиотеки дважды; замер раз в {self.args.sample_s:g} с, короткие пики могут не попасть)',
            f'- Память ядра после файлов: первый {growth[0] if growth else "?"} МБ, последний {growth[-1] if growth else "?"} МБ,'
            f' рост {growth[-1] - growth[0] if len(growth) > 1 else "нет данных"} МБ за {len(growth)} файлов',
            f'- CPU всего компьютера: в среднем {mean(cpu, 1)} %, пик {max(cpu, default="нет данных")} %',
            f'- CPU ядра и дочерних процессов, доля всех ядер: в среднем {mean(cpu_tree, 1)} %, пик {max(cpu_tree, default="нет данных")} %',
        ]
        if npu:
            lines.append(f'- NPU (счётчики Windows, engtype_neural): в среднем {mean(npu, 1)} %, пик {max(npu)} %;'
                         f' из них процессов Стенографа: в среднем {mean(npu_ours, 1)} %, пик {max(npu_ours, default=0)} %')
        else:
            lines.append('- NPU: не измерено (Windows не дала счётчиков NPU)')
        waits = [item['waiting'] for item in timeline]
        lines += [
            f'- Очередь ожидающих файлов, пик: {max(waits, default="?")}; подробно по времени — timeline.csv',
            f'- Логических процессоров: {psutil.cpu_count()}, памяти: {round(psutil.virtual_memory().total / 1024 ** 3)} ГБ,'
            f' encoder_device: {self.encoder_device}, модель голосов: {"есть" if self.speakers_model else "нет"}',
            f'- Python {platform.python_version()}, Windows {platform.release()}',
            f'- Ваши настройки после прогона прежние: {"ещё не проверено" if self.settings_same is None else "да" if self.settings_same else "НЕТ, проверьте"}',
            '',
            '## Как читать',
            '- files.csv: строка на файл. outcome: done, failed (код ошибки ядра), skipped (cloud — только в облаке,'
            ' остальное — код отказа при открытии), stalled (нет движения дольше --stall-min), interrupted, core_exit.',
            '- realtime_x: длительность звука / время от начала обработки до готовности. wait_s — ожидание в очереди.',
            '- unrecognized_share: доля времени частей реплик, где модель не дала текста.',
            '- timeline.csv: раз в несколько секунд очередь, память (МБ), CPU и NPU (%).',
            '- Не измеряется: GPU, диск, качество распознавания (слова не сравниваются).',
        ]
        return '\n'.join(lines) + '\n'


def main():
    if not sys.stdout.isatty():
        sys.stdout.reconfigure(encoding='utf-8')  # Redirected output: keep Russian readable.
    parser = argparse.ArgumentParser(description='Нагрузочный прогон на папке записей. Отчёт без путей и текстов.')
    parser.add_argument('folder', type=Path, help='папка с аудио и видео, берётся с подпапками')
    parser.add_argument('--limit', type=int, default=0, help='взять не больше N файлов; начните с 5')
    parser.add_argument('--out', type=Path, help='папка отчёта, по умолчанию load-test\\<дата-время> рядом с программой')
    parser.add_argument('--stall-min', type=float, default=60,
                        help='через сколько минут без движения бросить файл (загрузка моделей идёт без хода, не ставьте мало)')
    parser.add_argument('--sample-s', type=float, default=2, help='как часто замерять память и процессор')
    parser.add_argument('--keep-temp', action='store_true', help='не удалять временную папку с расшифровками')
    args = parser.parse_args()
    if not args.folder.is_dir():
        parser.error('нет такой папки')
    args.folder = args.folder.resolve()
    args.out = (args.out or ROOT / 'load-test' / time.strftime('%Y%m%d-%H%M%S')).resolve()
    return Run(args).go()


if __name__ == '__main__':
    raise SystemExit(main())
