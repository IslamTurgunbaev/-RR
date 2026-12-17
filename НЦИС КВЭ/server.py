from __future__ import annotations

import hashlib
import os
import shutil
import sqlite3
import uuid
import re
import secrets
import pyotp
import subprocess
import time
import json
import requests
from datetime import datetime
from pathlib import Path

from flask import Flask, jsonify, request, send_from_directory, session, send_file, has_request_context
from werkzeug.security import check_password_hash, generate_password_hash


ROOT = Path(__file__).resolve().parent
DB_PATH = ROOT / "ncis.db"
UPLOAD_ROOT = ROOT / "uploads"
BACKUP_ROOT = ROOT / "backups"
UPLOAD_ROOT.mkdir(exist_ok=True)
BACKUP_ROOT.mkdir(exist_ok=True)

app = Flask(__name__)
app.config["MAX_CONTENT_LENGTH"] = 100 * 1024 * 1024
app.config["SESSION_COOKIE_HTTPONLY"] = True
app.config["SESSION_COOKIE_SAMESITE"] = "Lax"
app.config["SESSION_COOKIE_SECURE"] = os.environ.get("NCIS_HTTPS", "0") == "1"
app.secret_key = os.environ.get("NCIS_SECRET", "local-development-only-change-in-production")
PORTAL_API_URL = os.environ.get("NCIS_PORTAL_API_URL", "").strip()
PORTAL_API_TOKEN = os.environ.get("NCIS_PORTAL_API_TOKEN", "").strip()
CLAMAV_PATH = os.environ.get("NCIS_CLAMAV_PATH", "").strip()

ALLOWED_EXTENSIONS = {
    ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".dwg", ".dxf",
    ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".zip",
}
LOGIN_FAILURES = {}
CSRF_TOKEN = "csrf_token"


def db():
    conn = sqlite3.connect(DB_PATH)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA foreign_keys = ON")
    return conn


def now():
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


def audit(conn, action, entity_type, entity_id, details=""):
    user_name = session.get("user_name", "Система") if has_request_context() else "Система"
    conn.execute(
        "INSERT INTO audit_log(time, action, entity_type, entity_id, user_name, details) VALUES (?, ?, ?, ?, ?, ?)",
        (now(), action, entity_type, str(entity_id), user_name, details),
    )


def user():
    if "user_id" not in session:
        return None
    conn = db()
    row = conn.execute("SELECT * FROM users WHERE id=?", (session["user_id"],)).fetchone()
    conn.close()
    return dict(row) if row else None


def require_auth():
    current = user()
    if not current:
        return None, (jsonify({"error": "Требуется авторизация"}), 401)
    return current, None


def require_role(current, roles):
    if current["role"] not in roles:
        return False
    return True


def require_access(current, organization_id):
    return current["role"] == "Аудитор / контролёр" or current["organization_id"] == organization_id


def scan_file(path):
    scanner = CLAMAV_PATH or shutil.which("clamscan") or shutil.which("clamdscan")
    if not scanner:
        return {"status": "Не настроена", "details": "ClamAV не установлен"}
    try:
        result = subprocess.run(
            [scanner, "--no-summary", str(path)],
            capture_output=True,
            text=True,
            timeout=120,
        )
        if result.returncode == 0:
            return {"status": "Чистый", "details": "Проверка ClamAV пройдена"}
        if result.returncode == 1:
            return {"status": "Обнаружена угроза", "details": result.stdout.strip()}
        return {"status": "Ошибка проверки", "details": result.stderr.strip() or result.stdout.strip()}
    except (OSError, subprocess.TimeoutExpired) as exc:
        return {"status": "Ошибка проверки", "details": str(exc)}


@app.before_request
def csrf_protection():
    if request.method in ("POST", "PUT", "PATCH", "DELETE") and "user_id" in session:
        if request.endpoint == "login":
            return None
        if request.headers.get("X-CSRF-Token") != session.get(CSRF_TOKEN):
            return jsonify({"error": "Недействительный CSRF-токен"}), 403


def init_db():
    conn = db()
    conn.executescript("""
        CREATE TABLE IF NOT EXISTS organizations (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            name TEXT UNIQUE NOT NULL,
            bin TEXT,
            status TEXT DEFAULT 'Активна'
        );
        CREATE TABLE IF NOT EXISTS users (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            login TEXT UNIQUE NOT NULL,
            password_hash TEXT NOT NULL,
            full_name TEXT NOT NULL,
            role TEXT NOT NULL,
            organization_id INTEGER,
            FOREIGN KEY (organization_id) REFERENCES organizations(id)
        );
        CREATE TABLE IF NOT EXISTS projects (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            system_id TEXT UNIQUE NOT NULL,
            name TEXT NOT NULL,
            address TEXT,
            customer TEXT,
            designer TEXT,
            expertise_type TEXT,
            stage TEXT,
            organization_id INTEGER NOT NULL,
            status TEXT NOT NULL DEFAULT 'На регистрации',
            updated_at TEXT NOT NULL,
            FOREIGN KEY (organization_id) REFERENCES organizations(id)
        );
        CREATE TABLE IF NOT EXISTS documents (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            project_id INTEGER NOT NULL,
            title TEXT NOT NULL,
            original_name TEXT NOT NULL,
            stored_name TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            sha256 TEXT NOT NULL,
            version INTEGER NOT NULL DEFAULT 1,
            author TEXT NOT NULL,
            uploaded_at TEXT NOT NULL,
            classification TEXT DEFAULT 'Конфиденциальные',
            FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS comments (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            project_id INTEGER NOT NULL,
            document_id INTEGER,
            section_name TEXT,
            text TEXT NOT NULL,
            normative_basis TEXT,
            category TEXT,
            due_date TEXT,
            status TEXT NOT NULL DEFAULT 'Подготовлено',
            author TEXT NOT NULL,
            created_at TEXT NOT NULL,
            FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE,
            FOREIGN KEY (document_id) REFERENCES documents(id)
        );
        CREATE TABLE IF NOT EXISTS expert_groups (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            project_id INTEGER NOT NULL,
            name TEXT NOT NULL,
            leader_name TEXT,
            status TEXT DEFAULT 'Сформирована',
            FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS conclusions (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            project_id INTEGER UNIQUE NOT NULL,
            conclusion_text TEXT NOT NULL,
            signatory TEXT,
            signature_hash TEXT,
            signed_at TEXT,
            version INTEGER DEFAULT 1,
            FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS audit_log (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            time TEXT NOT NULL,
            action TEXT NOT NULL,
            entity_type TEXT NOT NULL,
            entity_id TEXT,
            user_name TEXT,
            details TEXT
        );
        CREATE TABLE IF NOT EXISTS portal_queue (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            project_id INTEGER NOT NULL,
            operation TEXT NOT NULL,
            payload TEXT NOT NULL,
            correlation_id TEXT NOT NULL,
            status TEXT DEFAULT 'Ожидает отправки',
            response TEXT,
            attempts INTEGER DEFAULT 0,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE
        );
    """)
    for statement in (
        "ALTER TABLE users ADD COLUMN mfa_enabled INTEGER DEFAULT 0",
        "ALTER TABLE users ADD COLUMN active INTEGER DEFAULT 1",
        "ALTER TABLE users ADD COLUMN mfa_secret TEXT",
        "ALTER TABLE projects ADD COLUMN location TEXT",
        "ALTER TABLE projects ADD COLUMN portal_project_id TEXT",
    ):
        try:
            conn.execute(statement)
        except sqlite3.OperationalError:
            pass
    conn.executescript("""
        CREATE TABLE IF NOT EXISTS system_settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS incidents (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            severity TEXT NOT NULL,
            title TEXT NOT NULL,
            details TEXT,
            status TEXT DEFAULT 'Новый',
            created_at TEXT NOT NULL,
            resolved_at TEXT
        );
        CREATE TABLE IF NOT EXISTS signature_certificates (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            user_id INTEGER NOT NULL,
            subject TEXT NOT NULL,
            issuer TEXT,
            serial TEXT,
            valid_from TEXT,
            valid_to TEXT,
            pem_or_p12_path TEXT,
            active INTEGER DEFAULT 1,
            FOREIGN KEY (user_id) REFERENCES users(id)
        );
    """)

    org_count = conn.execute("SELECT COUNT(*) FROM organizations").fetchone()[0]
    if org_count == 0:
        org1 = conn.execute("INSERT INTO organizations(name, bin) VALUES (?, ?)",
                            ("ООО «Эксперт-Казахстан»", "000000000001")).lastrowid
        org2 = conn.execute("INSERT INTO organizations(name, bin) VALUES (?, ?)",
                            ("АО «Капстройэкспертиза»", "000000000002")).lastrowid
        conn.execute("INSERT INTO users(login,password_hash,full_name,role,organization_id) VALUES (?,?,?,?,?)",
                     ("admin", generate_password_hash("admin123"), "Адиль Касенов",
                      "Руководитель экспертной группы", org1))
        conn.execute("INSERT INTO users(login,password_hash,full_name,role,organization_id) VALUES (?,?,?,?,?)",
                     ("signer", generate_password_hash("signer123"), "Рустам Мусаев",
                      "Подписант / руководитель организации", org1))
        conn.execute("INSERT INTO users(login,password_hash,full_name,role,organization_id) VALUES (?,?,?,?,?)",
                     ("auditor", generate_password_hash("auditor123"), "Гульнара Ибрагимова",
                      "Аудитор / контролёр", org2))
        conn.execute("INSERT INTO users(login,password_hash,full_name,role,organization_id) VALUES (?,?,?,?,?)",
                     ("operator", generate_password_hash("operator123"), "Оператор Системы",
                      "Системный администратор оператора", org1))

        seed = [
            ("КВЭ-2026-00142", "ЖК «Алатау»", "г. Алматы, ул. Аль-Фараби", "СеверСтрой",
             "Alatau Engineering", "Комплексная вневедомственная", "Проектная документация",
             org1, "На рассмотрении"),
            ("КВЭ-2026-00138", "Бизнес-центр «Nomad Plaza»", "г. Астана, пр. Мангилик Ел",
             "Nomad Development", "APM Architect", "Архитектурная", "Проектная документация",
             org2, "На доработке"),
            ("КВЭ-2026-00131", "Многопрофильная больница", "г. Шымкент, мкр. Каратау",
             "SK Health", "Med Project", "Комплексная вневедомственная", "Рабочая документация",
             org1, "Заключение готово"),
        ]
        for row in seed:
            conn.execute("""
                INSERT INTO projects(system_id,name,address,customer,designer,expertise_type,stage,organization_id,status,updated_at)
                VALUES (?,?,?,?,?,?,?,?,?,?)
            """, (*row, now()))
        audit(conn, "Инициализация Системы", "Система", "-", "Созданы тестовые организации и данные")
    conn.commit()
    conn.close()


init_db()


@app.after_request
def security_headers(response):
    response.headers["X-Content-Type-Options"] = "nosniff"
    response.headers["X-Frame-Options"] = "DENY"
    response.headers["Referrer-Policy"] = "strict-origin-when-cross-origin"
    return response


@app.route("/")
def index():
    return send_from_directory(ROOT, "index.html")


@app.route("/<path:name>")
def assets(name):
    if name.startswith(("uploads/", "backups/")):
        return "Доступ запрещён", 403
    return send_from_directory(ROOT, name)


@app.route("/api/login", methods=["POST"])
def login():
    data = request.get_json(silent=True) or {}
    login_name = str(data.get("login", "")).strip()
    ip = request.headers.get("X-Forwarded-For", request.remote_addr or "unknown")
    key = f"{ip}:{login_name}"
    failures = LOGIN_FAILURES.get(key, 0)
    if failures >= 5:
        return jsonify({"error": "Слишком много неудачных попыток входа"}), 429
    conn = db()
    row = conn.execute("SELECT * FROM users WHERE login=?", (login_name,)).fetchone()
    if not row or not check_password_hash(row["password_hash"], data.get("password", "")):
        LOGIN_FAILURES[key] = failures + 1
        conn.close()
        return jsonify({"error": "Неверный логин или пароль"}), 401
    if row["mfa_enabled"] and not row["mfa_secret"]:
        conn.close()
        return jsonify({"error": "МФА настроена некорректно"}), 403
    if row["mfa_enabled"]:
        code = str(data.get("mfa_code", "")).strip()
        if not pyotp.TOTP(row["mfa_secret"]).verify(code, valid_window=1):
            LOGIN_FAILURES[key] = failures + 1
            conn.close()
            return jsonify({"error": "Неверный одноразовый код МФА"}), 401
    LOGIN_FAILURES.pop(key, None)
    session["user_id"] = row["id"]
    session["user_name"] = row["full_name"]
    session[CSRF_TOKEN] = secrets.token_urlsafe(32)
    if row["active"] == 0:
        conn.close()
        session.clear()
        return jsonify({"error": "Учётная запись деактивирована"}), 403
    audit(conn, "Вход в Систему", "Пользователь", row["id"], "Успешная авторизация")
    conn.commit()
    conn.close()
    return jsonify({"ok": True, "csrf_token": session[CSRF_TOKEN], "user": {
        "name": row["full_name"], "role": row["role"], "organization_id": row["organization_id"],
    }})


@app.route("/api/logout", methods=["POST"])
def logout():
    conn = db()
    audit(conn, "Выход из Системы", "Пользователь", session.get("user_id", "-"), "")
    conn.commit()
    conn.close()
    session.clear()
    return jsonify({"ok": True})


@app.route("/api/me")
def me():
    current, error = require_auth()
    if error:
        return error
    return jsonify({"name": current["full_name"], "role": current["role"],
                    "organization_id": current["organization_id"],
                    "csrf_token": session.get(CSRF_TOKEN)})


@app.route("/api/mfa/setup", methods=["POST"])
def mfa_setup():
    current, error = require_auth()
    if error:
        return error
    secret = pyotp.random_base32()
    conn = db()
    conn.execute("UPDATE users SET mfa_secret=?, mfa_enabled=1 WHERE id=?",
                 (secret, current["id"]))
    audit(conn, "Настройка МФА", "Пользователь", current["id"],
          "Для учётной записи включена многофакторная аутентификация")
    conn.commit()
    conn.close()
    return jsonify({
        "ok": True,
        "secret": secret,
        "provisioning_uri": pyotp.totp.TOTP(secret).provisioning_uri(
            name=current["login"], issuer_name="НЦИС-КВЭ"
        ),
    })


@app.route("/api/projects")
def projects():
    current, error = require_auth()
    if error:
        return error
    conn = db()
    if current["role"] == "Аудитор / контролёр":
        rows = conn.execute("""
            SELECT p.id,p.system_id,p.status,p.updated_at,o.name AS organization
            FROM projects p JOIN organizations o ON o.id=p.organization_id
            ORDER BY p.id DESC
        """).fetchall()
    else:
        rows = conn.execute("""
            SELECT p.*, o.name AS organization
            FROM projects p JOIN organizations o ON o.id=p.organization_id
            WHERE p.organization_id=?
            ORDER BY p.id DESC
        """, (current["organization_id"],)).fetchall()
    result = []
    for row in rows:
        item = dict(row)
        item["comments"] = conn.execute(
            "SELECT COUNT(*) FROM comments WHERE project_id=?", (row["id"],)
        ).fetchone()[0]
        result.append(item)
    conn.close()
    return jsonify(result)


@app.route("/api/projects", methods=["POST"])
def create_project():
    current, error = require_auth()
    if error:
        return error
    if not require_role(current, (
        "Системный администратор оператора", "Администратор экспертной организации",
        "Руководитель экспертной группы",
    )):
        return jsonify({"error": "Недостаточно полномочий"}), 403
    data = request.get_json(silent=True) or {}
    required = ["name", "address", "customer", "designer"]
    if any(not str(data.get(field, "")).strip() for field in required):
        return jsonify({"error": "Заполните обязательные поля"}), 400
    conn = db()
    count = conn.execute("SELECT COUNT(*) FROM projects").fetchone()[0]
    system_id = f"КВЭ-{datetime.now().year}-{count + 143:05d}"
    conn.execute("""
        INSERT INTO projects(system_id,name,address,customer,designer,expertise_type,stage,organization_id,status,updated_at)
        VALUES (?,?,?,?,?,?,?,?,?,?)
    """, (system_id, data["name"].strip(), data["address"].strip(), data["customer"].strip(),
          data["designer"].strip(), data.get("type", "Комплексная вневедомственная"),
          data.get("stage", "Проектная документация"), current["organization_id"],
          "На регистрации", now()))
    project_id = conn.execute("SELECT id FROM projects WHERE system_id=?", (system_id,)).fetchone()[0]
    audit(conn, "Создание проекта", "Проект", project_id, system_id)
    conn.commit()
    conn.close()
    return jsonify({"ok": True, "system_id": system_id}), 201


@app.route("/api/projects/<int:project_id>/status", methods=["PATCH"])
def change_status(project_id):
    current, error = require_auth()
    if error:
        return error
    data = request.get_json(silent=True) or {}
    allowed_statuses = {
        "На регистрации", "На рассмотрении", "На доработке",
        "Заключение готово", "Возвращён заказчику", "Архивирован",
    }
    if data.get("status") not in allowed_statuses:
        return jsonify({"error": "Недопустимый статус"}), 400
    if not require_role(current, (
        "Системный администратор оператора", "Администратор экспертной организации",
        "Руководитель экспертной группы",
    )):
        return jsonify({"error": "Недостаточно полномочий"}), 403
    conn = db()
    row = conn.execute("SELECT * FROM projects WHERE id=?", (project_id,)).fetchone()
    if not row:
        conn.close()
        return jsonify({"error": "Проект не найден"}), 404
    if row["organization_id"] != current["organization_id"] and current["role"] != "Аудитор / контролёр":
        conn.close()
        return jsonify({"error": "Нет доступа к проекту другой организации"}), 403
    conn.execute("UPDATE projects SET status=?, updated_at=? WHERE id=?",
                 (data["status"], now(), project_id))
    audit(conn, "Изменение статуса", "Проект", project_id, data["status"])
    conn.commit()
    conn.close()
    return jsonify({"ok": True})


@app.route("/api/projects/<int:project_id>/documents", methods=["POST"])
def upload_document(project_id):
    current, error = require_auth()
    if error:
        return error
    file = request.files.get("file")
    if not file or not file.filename:
        return jsonify({"error": "Файл не выбран"}), 400
    if not require_role(current, (
        "Системный администратор оператора", "Администратор экспертной организации",
        "Руководитель экспертной группы", "Эксперт по разделу", "Заказчик / проектировщик",
    )):
        return jsonify({"error": "Недостаточно полномочий"}), 403
    suffix = Path(file.filename).suffix.lower()
    if suffix not in ALLOWED_EXTENSIONS:
        return jsonify({"error": "Недопустимый формат файла"}), 400
    conn = db()
    project = conn.execute("SELECT * FROM projects WHERE id=?", (project_id,)).fetchone()
    if not project:
        conn.close()
        return jsonify({"error": "Проект не найден"}), 404
    if project["organization_id"] != current["organization_id"] and current["role"] != "Аудитор / контролёр":
        conn.close()
        return jsonify({"error": "Нет доступа"}), 403
    project_dir = UPLOAD_ROOT / str(project_id)
    project_dir.mkdir(parents=True, exist_ok=True)
    data = file.read()
    if len(data) > 100 * 1024 * 1024:
        return jsonify({"error": "Превышен лимит размера файла"}), 400
    if b"MZ" in data[:64]:
        return jsonify({"error": "Исполняемый файл запрещён"}), 400
    sha = hashlib.sha256(data).hexdigest()
    original_name = re.sub(r'[<>:"/\\|?*\x00-\x1f]', "_", Path(file.filename).name)
    safe_name = f"{uuid.uuid4().hex}{suffix}"
    stored_path = project_dir / safe_name
    stored_path.write_bytes(data)
    scan = scan_file(stored_path)
    if scan["status"] in ("Обнаружена угроза", "Ошибка проверки"):
        stored_path.unlink(missing_ok=True)
        conn.execute("""
            INSERT INTO incidents(severity,title,details,status,created_at)
            VALUES (?,?,?,?,?)
        """, ("Высокая" if scan["status"] == "Обнаружена угроза" else "Средняя",
              "Отказ загрузки файла",
              f"{original_name}: {scan['details']}",
              "Новый", now()))
        audit(conn, "Отказ вирусной проверки", "Документ", project_id,
              f"{original_name}: {scan['status']}")
        conn.commit()
        conn.close()
        return jsonify({"error": "Файл отклонён проверкой безопасности",
                        "scan_status": scan["status"]}), 400
    version = conn.execute(
        "SELECT COALESCE(MAX(version),0)+1 FROM documents WHERE project_id=?",
        (project_id,),
    ).fetchone()[0]
    conn.execute("""
        INSERT INTO documents(project_id,title,original_name,stored_name,size_bytes,sha256,version,author,uploaded_at)
        VALUES (?,?,?,?,?,?,?,?,?)
    """, (project_id, request.form.get("title", original_name), original_name, str(project_dir / safe_name),
          len(data), sha, version, current["full_name"], now()))
    audit(conn, "Загрузка документа", "Документ", project_id,
          f"{original_name}; версия {version}; SHA-256 {sha}; антивирус: {scan['status']}")
    conn.commit()
    conn.close()
    return jsonify({"ok": True, "sha256": sha, "version": version})


@app.route("/api/projects/<int:project_id>/documents")
def documents(project_id):
    current, error = require_auth()
    if error:
        return error
    conn = db()
    project = conn.execute("SELECT * FROM projects WHERE id=?", (project_id,)).fetchone()
    if not project or (project["organization_id"] != current["organization_id"] and current["role"] != "Аудитор / контролёр"):
        conn.close()
        return jsonify({"error": "Нет доступа"}), 403
    rows = conn.execute(
        "SELECT * FROM documents WHERE project_id=? ORDER BY version DESC", (project_id,)
    ).fetchall()
    conn.close()
    return jsonify([dict(row) for row in rows])


@app.route("/api/documents/<int:document_id>/download")
def download_document(document_id):
    current, error = require_auth()
    if error:
        return error
    conn = db()
    row = conn.execute("""
        SELECT d.*, p.organization_id FROM documents d
        JOIN projects p ON p.id=d.project_id WHERE d.id=?
    """, (document_id,)).fetchone()
    conn.close()
    if not row or (row["organization_id"] != current["organization_id"] and current["role"] != "Аудитор / контролёр"):
        return jsonify({"error": "Нет доступа"}), 403
    audit_conn = db()
    audit(audit_conn, "Просмотр документа", "Документ", document_id, "Запрошено скачивание")
    audit_conn.commit()
    audit_conn.close()
    return send_file(row["stored_name"], as_attachment=True, download_name=row["original_name"])


@app.route("/api/projects/<int:project_id>/comments", methods=["GET", "POST"])
def comments(project_id):
    current, error = require_auth()
    if error:
        return error
    conn = db()
    project = conn.execute("SELECT * FROM projects WHERE id=?", (project_id,)).fetchone()
    if not project or (project["organization_id"] != current["organization_id"] and current["role"] != "Аудитор / контролёр"):
        conn.close()
        return jsonify({"error": "Нет доступа"}), 403
    if request.method == "GET":
        rows = conn.execute("SELECT * FROM comments WHERE project_id=? ORDER BY id DESC", (project_id,)).fetchall()
        conn.close()
        return jsonify([dict(row) for row in rows])
    data = request.get_json(silent=True) or {}
    conn.execute("""
        INSERT INTO comments(project_id,document_id,section_name,text,normative_basis,category,due_date,status,author,created_at)
        VALUES (?,?,?,?,?,?,?,?,?,?)
    """, (project_id, data.get("document_id"), data.get("section_name"),
          data["text"], data.get("normative_basis"), data.get("category"),
          data.get("due_date"), "Подготовлено", current["full_name"], now()))
    audit(conn, "Создание замечания", "Замечание", project_id, data["text"])
    conn.commit()
    conn.close()
    return jsonify({"ok": True}), 201


@app.route("/api/comments/<int:comment_id>/status", methods=["PATCH"])
def change_comment_status(comment_id):
    current, error = require_auth()
    if error:
        return error
    data = request.get_json(silent=True) or {}
    allowed = {"Подготовлено", "Направлено", "Ответ получен", "Принято", "Не принято", "Закрыто"}
    status = data.get("status")
    if status not in allowed:
        return jsonify({"error": "Недопустимый статус замечания"}), 400
    conn = db()
    row = conn.execute("""
        SELECT c.*, p.organization_id FROM comments c
        JOIN projects p ON p.id=c.project_id WHERE c.id=?
    """, (comment_id,)).fetchone()
    if not row:
        conn.close()
        return jsonify({"error": "Замечание не найдено"}), 404
    if not require_access(current, row["organization_id"]):
        conn.close()
        return jsonify({"error": "Нет доступа"}), 403
    conn.execute("UPDATE comments SET status=? WHERE id=?", (status, comment_id))
    audit(conn, "Изменение статуса замечания", "Замечание", comment_id, status)
    conn.commit()
    conn.close()
    return jsonify({"ok": True})


@app.route("/api/projects/<int:project_id>/conclusion", methods=["POST"])
def conclusion(project_id):
    current, error = require_auth()
    if error:
        return error
    if current["role"] not in ("Подписант / руководитель организации", "Руководитель экспертной группы"):
        return jsonify({"error": "Недостаточно полномочий для подписания"}), 403
    data = request.get_json(silent=True) or {}
    text = str(data.get("text", "")).strip()
    if not text:
        return jsonify({"error": "Текст заключения обязателен"}), 400
    conn = db()
    project = conn.execute("SELECT * FROM projects WHERE id=?", (project_id,)).fetchone()
    if not project or project["organization_id"] != current["organization_id"]:
        conn.close()
        return jsonify({"error": "Нет доступа"}), 403
    cert = conn.execute(
        "SELECT * FROM signature_certificates WHERE user_id=? AND active=1",
        (current["id"],),
    ).fetchone()
    if not cert:
        conn.close()
        return jsonify({"error": "Для подписи требуется зарегистрированный сертификат ЭЦП"}), 409
    if cert["valid_to"]:
        try:
            if datetime.strptime(cert["valid_to"], "%Y-%m-%d") < datetime.now():
                conn.close()
                return jsonify({"error": "Срок действия сертификата ЭЦП истёк"}), 409
        except ValueError:
            conn.close()
            return jsonify({"error": "Некорректная дата окончания сертификата"}), 409
    if not os.environ.get("NCIS_SIGNATURE_ADAPTER"):
        conn.close()
        return jsonify({"error": "Криптопровайдер ЭЦП не настроен"}), 501
    open_comments = conn.execute(
        "SELECT COUNT(*) FROM comments WHERE project_id=? AND status NOT IN ('Закрыто','Принято')",
        (project_id,),
    ).fetchone()[0]
    if open_comments:
        conn.close()
        return jsonify({"error": "Заключение запрещено: есть незакрытые замечания"}), 409
    existing = conn.execute("SELECT * FROM conclusions WHERE project_id=?", (project_id,)).fetchone()
    if existing:
        conn.close()
        return jsonify({"error": "Подписанное заключение нельзя изменять; оформите новую версию"}), 409
    payload = f"{project_id}|{text}|{current['full_name']}|{now()}".encode("utf-8")
    adapter = os.environ["NCIS_SIGNATURE_ADAPTER"]
    try:
        signature_result = subprocess.run(
            [adapter],
            input=payload,
            capture_output=True,
            timeout=60,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        conn.close()
        return jsonify({"error": "Криптопровайдер недоступен", "details": str(exc)}), 502
    if signature_result.returncode != 0:
        details = signature_result.stderr.decode("utf-8", "replace").strip()
        conn.close()
        return jsonify({"error": "ЭЦП не выполнена", "details": details}), 502
    signature = signature_result.stdout.decode("ascii", "replace").strip()
    if not signature:
        conn.close()
        return jsonify({"error": "Криптопровайдер не вернул подпись"}), 502
    conn.execute("""
        INSERT INTO conclusions(project_id,conclusion_text,signatory,signature_hash,signed_at,version)
        VALUES (?,?,?,?,?,1)
        ON CONFLICT(project_id) DO UPDATE SET conclusion_text=excluded.conclusion_text,
        signatory=excluded.signatory, signature_hash=excluded.signature_hash,
        signed_at=excluded.signed_at, version=conclusions.version+1
    """, (project_id, text, current["full_name"], signature, now()))
    conn.execute("UPDATE projects SET status='Заключение готово', updated_at=? WHERE id=?", (now(), project_id))
    audit(conn, "Подписание заключения", "Заключение", project_id,
          f"Контрольная сумма подписи {signature}")
    conn.commit()
    conn.close()
    return jsonify({"ok": True, "signature_hash": signature})


@app.route("/api/audit")
def audit_log():
    current, error = require_auth()
    if error:
        return error
    conn = db()
    rows = conn.execute("SELECT * FROM audit_log ORDER BY id DESC LIMIT 300").fetchall()
    conn.close()
    return jsonify([dict(row) for row in rows])


@app.route("/api/signature/certificate", methods=["POST"])
def register_certificate():
    current, error = require_auth()
    if error:
        return error
    if current["role"] not in ("Подписант / руководитель организации",
                               "Руководитель экспертной группы"):
        return jsonify({"error": "Недостаточно полномочий"}), 403
    data = request.get_json(silent=True) or {}
    required = ("subject", "serial")
    if any(not str(data.get(field, "")).strip() for field in required):
        return jsonify({"error": "Укажите субъект и серийный номер сертификата"}), 400
    conn = db()
    conn.execute("UPDATE signature_certificates SET active=0 WHERE user_id=?", (current["id"],))
    conn.execute("""
        INSERT INTO signature_certificates(
            user_id,subject,issuer,serial,valid_from,valid_to,pem_or_p12_path,active
        ) VALUES (?,?,?,?,?,?,?,1)
    """, (current["id"], data["subject"].strip(), data.get("issuer", ""),
          data["serial"].strip(), data.get("valid_from", ""), data.get("valid_to", ""),
          data.get("pem_or_p12_path", "")))
    audit(conn, "Регистрация сертификата ЭЦП", "Сертификат", current["id"],
          f"{data['subject']} / {data['serial']}")
    conn.commit()
    conn.close()
    return jsonify({"ok": True}), 201


@app.route("/api/backup", methods=["POST"])
def backup():
    current, error = require_auth()
    if error:
        return error
    if current["role"] not in ("Системный администратор оператора", "Руководитель экспертной группы"):
        return jsonify({"error": "Недостаточно полномочий"}), 403
    name = f"ncis-{datetime.now().strftime('%Y%m%d-%H%M%S')}.db"
    target = BACKUP_ROOT / name
    shutil.copy2(DB_PATH, target)
    conn = db()
    audit(conn, "Резервное копирование", "Система", "-", str(target))
    conn.commit()
    conn.close()
    return jsonify({"ok": True, "backup": name})


@app.route("/api/restore/<backup_name>", methods=["POST"])
def restore(backup_name):
    current, error = require_auth()
    if error:
        return error
    if current["role"] != "Системный администратор оператора":
        return jsonify({"error": "Недостаточно полномочий"}), 403
    if not re.fullmatch(r"ncis-[0-9]{8}-[0-9]{6}\.db", backup_name):
        return jsonify({"error": "Недопустимое имя резервной копии"}), 400
    source = BACKUP_ROOT / backup_name
    if not source.is_file():
        return jsonify({"error": "Резервная копия не найдена"}), 404
    shutil.copy2(source, DB_PATH)
    audit(db(), "Восстановление резервной копии", "Система", "-", backup_name)
    return jsonify({"ok": True, "restored": backup_name})


@app.route("/api/portal/queue", methods=["GET", "POST"])
def portal_queue():
    current, error = require_auth()
    if error:
        return error
    conn = db()
    if request.method == "GET":
        if current["role"] == "Аудитор / контролёр":
            rows = conn.execute("SELECT * FROM portal_queue ORDER BY id DESC").fetchall()
        else:
            rows = conn.execute("""
                SELECT q.* FROM portal_queue q JOIN projects p ON p.id=q.project_id
                WHERE p.organization_id=? ORDER BY q.id DESC
            """, (current["organization_id"],)).fetchall()
        conn.close()
        return jsonify([dict(row) for row in rows])
    data = request.get_json(silent=True) or {}
    project_id = data.get("project_id")
    operation = str(data.get("operation", "")).strip()
    payload = str(data.get("payload", "")).strip()
    if not project_id or not operation or not payload:
        conn.close()
        return jsonify({"error": "Не заполнены обязательные поля очереди"}), 400
    project = conn.execute("SELECT * FROM projects WHERE id=?", (project_id,)).fetchone()
    if not project or project["organization_id"] != current["organization_id"]:
        conn.close()
        return jsonify({"error": "Нет доступа"}), 403
    correlation_id = str(uuid.uuid4())
    conn.execute("""
        INSERT INTO portal_queue(project_id,operation,payload,correlation_id,status,attempts,created_at,updated_at)
        VALUES (?,?,?,?,?,?,?,?)
    """, (project_id, operation, payload, correlation_id, "Ожидает отправки", 0, now(), now()))
    audit(conn, "Создание сообщения Портала", "Очередь Портала", project_id, correlation_id)
    conn.commit()
    conn.close()
    return jsonify({"ok": True, "correlation_id": correlation_id}), 201


@app.route("/api/report")
def report():
    current, error = require_auth()
    if error:
        return error
    conn = db()
    if current["role"] == "Аудитор / контролёр":
        rows = conn.execute("""
            SELECT status, COUNT(*) AS count FROM projects GROUP BY status
        """).fetchall()
    else:
        rows = conn.execute("""
            SELECT status, COUNT(*) AS count FROM projects
            WHERE organization_id=? GROUP BY status
        """, (current["organization_id"],)).fetchall()
    conn.close()
    return jsonify([dict(row) for row in rows])


@app.route("/api/health")
def health():
    conn = db()
    checks = {
        "database": "ok",
        "uploads": "ok" if UPLOAD_ROOT.is_dir() else "error",
        "backups": "ok" if BACKUP_ROOT.is_dir() else "error",
    }
    try:
        conn.execute("SELECT 1").fetchone()
    except sqlite3.Error:
        checks["database"] = "error"
    conn.close()
    scanner = CLAMAV_PATH or shutil.which("clamscan") or shutil.which("clamdscan")
    checks["antivirus"] = "configured" if scanner else "not_configured"
    checks["portal_api"] = "configured" if PORTAL_API_URL else "not_configured"
    return jsonify({"status": "ok" if all(v != "error" for v in checks.values()) else "degraded",
                    "checks": checks,
                    "time": now()})


@app.route("/api/system/settings", methods=["GET", "PUT"])
def system_settings():
    current, error = require_auth()
    if error:
        return error
    if current["role"] != "Системный администратор оператора":
        return jsonify({"error": "Недостаточно полномочий"}), 403
    conn = db()
    if request.method == "GET":
        rows = conn.execute("SELECT * FROM system_settings").fetchall()
        conn.close()
        return jsonify([dict(row) for row in rows])
    data = request.get_json(silent=True) or {}
    allowed = {"rpo_minutes", "rto_minutes", "sla_percent", "retention_days",
               "language_default", "portal_api_base", "portal_auth_type"}
    for key, value in data.items():
        if key in allowed:
            conn.execute("""
                INSERT INTO system_settings(key,value,updated_at) VALUES (?,?,?)
                ON CONFLICT(key) DO UPDATE SET value=excluded.value,updated_at=excluded.updated_at
            """, (key, str(value), now()))
    audit(conn, "Изменение системных настроек", "Система", "-", json.dumps(data, ensure_ascii=False))
    conn.commit()
    conn.close()
    return jsonify({"ok": True})


@app.route("/api/portal/queue/<int:queue_id>/send", methods=["POST"])
def send_portal_message(queue_id):
    current, error = require_auth()
    if error:
        return error
    if not PORTAL_API_URL:
        return jsonify({"error": "NCIS_PORTAL_API_URL не настроен"}), 409
    conn = db()
    row = conn.execute("""
        SELECT q.*, p.organization_id FROM portal_queue q
        JOIN projects p ON p.id=q.project_id WHERE q.id=?
    """, (queue_id,)).fetchone()
    if not row:
        conn.close()
        return jsonify({"error": "Сообщение не найдено"}), 404
    if not require_access(current, row["organization_id"]):
        conn.close()
        return jsonify({"error": "Нет доступа"}), 403
    headers = {"Content-Type": "application/json",
               "X-Correlation-ID": row["correlation_id"]}
    if PORTAL_API_TOKEN:
        headers["Authorization"] = f"Bearer {PORTAL_API_TOKEN}"
    try:
        response = requests.post(
            PORTAL_API_URL,
            headers=headers,
            json=json.loads(row["payload"]),
            timeout=30,
        )
        status = "Отправлено" if response.ok else "Ошибка доставки"
        attempts = row["attempts"] + 1
        conn.execute("""
            UPDATE portal_queue SET status=?, response=?, attempts=?, updated_at=? WHERE id=?
        """, (status, f"{response.status_code}: {response.text[:4000]}", attempts, now(), queue_id))
        audit(conn, "Отправка в Портал", "Очередь Портала", queue_id,
              f"Корреляция {row['correlation_id']}; HTTP {response.status_code}")
        conn.commit()
        conn.close()
        return jsonify({"ok": response.ok, "status": status,
                        "correlation_id": row["correlation_id"],
                        "http_status": response.status_code})
    except requests.RequestException as exc:
        attempts = row["attempts"] + 1
        conn.execute("""
            UPDATE portal_queue SET status='Ошибка доставки', response=?, attempts=?, updated_at=? WHERE id=?
        """, (str(exc), attempts, now(), queue_id))
        audit(conn, "Ошибка отправки в Портал", "Очередь Портала", queue_id, str(exc))
        conn.commit()
        conn.close()
        return jsonify({"ok": False, "status": "Ошибка доставки",
                        "correlation_id": row["correlation_id"]}), 502


if __name__ == "__main__":
    app.run(host="127.0.0.1", port=8080, debug=False)
