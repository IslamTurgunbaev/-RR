let projects = [];
let currentUser = null;
let selectedProjectId = null;
let csrfToken = "";

const translations = {
  ru: {
    pageDashboard: "Главная",
    pageProjects: "Проекты",
    pageGroups: "Экспертные группы",
    pageDocuments: "Документы",
    pageJournals: "Журналы",
    welcome: "Добро пожаловать в НЦИС-КВЭ",
    newProject: "Новый проект",
  },
  kk: {
    pageDashboard: "Басты бет",
    pageProjects: "Жобалар",
    pageGroups: "Сарапшылар топтары",
    pageDocuments: "Құжаттар",
    pageJournals: "Журналдар",
    welcome: "НЦИС-КВЭ жүйесіне қош келдіңіз",
    newProject: "Жаңа жоба",
  }
};

function applyLanguage(language) {
  document.documentElement.lang = language;
  localStorage.setItem("ncis_language", language);
  const map = translations[language];
  const selectors = {
    "[data-view=\"dashboard\"]": map.pageDashboard,
    "[data-view=\"projects\"]": map.pageProjects,
    "[data-view=\"groups\"]": map.pageGroups,
    "[data-view=\"documents\"]": map.pageDocuments,
    "[data-view=\"journals\"]": map.pageJournals,
  };
  Object.entries(selectors).forEach(([selector, text]) => {
    const element = document.querySelector(selector);
    if (element) element.lastChild.textContent = ` ${text}`;
  });
  const welcome = document.querySelector(".welcome h2");
  if (welcome) welcome.textContent = map.welcome;
  const newButtons = document.querySelectorAll("#createProjectBtn, #createProjectBtn2");
  newButtons.forEach(button => {
    if (button.id === "createProjectBtn") button.textContent = `＋ ${map.newProject}`;
  });
}

const $ = (selector) => document.querySelector(selector);
const $$ = (selector) => [...document.querySelectorAll(selector)];

function escapeHtml(value) {
  return String(value ?? "").replace(/[&<>"']/g, (char) => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#039;"
  })[char]);
}

function badge(status) {
  const cls = status === "На рассмотрении" ? "review"
    : status === "Заключение готово" ? "done"
    : status === "На доработке" ? "work" : "reg";
  return `<span class="badge ${cls}">${escapeHtml(status)}</span>`;
}

async function api(path, options = {}) {
  const headers = new Headers(options.headers || {});
  if (options.body && !(options.body instanceof FormData) && !headers.has("Content-Type")) {
    headers.set("Content-Type", "application/json");
  }
  if (csrfToken && ["POST", "PUT", "PATCH", "DELETE"].includes((options.method || "GET").toUpperCase())) {
    headers.set("X-CSRF-Token", csrfToken);
  }
  const response = await fetch(path, {
    ...options,
    headers
  });
  if (response.status === 401) {
    $("#loginScreen").classList.remove("hidden");
  }
  const data = await response.json().catch(() => ({}));
  if (!response.ok) throw new Error(data.error || "Ошибка запроса");
  return data;
}

async function loadMe() {
  try {
    currentUser = await api("/api/me");
    csrfToken = currentUser.csrf_token || csrfToken;
    $("#loginScreen").classList.add("hidden");
    $(".profile strong").textContent = currentUser.name;
    $(".profile span").textContent = currentUser.role;
    await loadProjects();
  } catch {
    $("#loginScreen").classList.remove("hidden");
  }
}

async function loadProjects() {
  projects = await api("/api/projects");
  renderAll();
}

function renderDashboard() {
  $("#statTotal").textContent = projects.length;
  $("#statReview").textContent = projects.filter(p => p.status === "На рассмотрении").length;
  $("#statDone").textContent = projects.filter(p => p.status === "Заключение готово").length;
  $("#statComments").textContent = projects.reduce((sum, p) => sum + (p.comments || 0), 0);
  $("#projectCountBadge").textContent = projects.length;
  $("#recentProjects").innerHTML = projects.slice(0, 4).map(p => `
    <button class="project-row project-open" data-project="${p.id}" style="width:100%;border:0;border-bottom:1px solid #edf0f1;background:white;text-align:left">
      <div class="project-icon">▤</div>
      <div><strong>${escapeHtml(p.name)}</strong><span>${escapeHtml(p.system_id)} · ${escapeHtml(p.address)}</span></div>
      ${badge(p.status)}
    </button>`).join("");
  bindProjectOpen();
  $("#urgentComments").innerHTML = projects.slice(0, 2).map(p => `
    <button class="comment-row project-open" data-project="${p.id}" style="width:100%;border:0;border-left:0;border-right:0;background:white;text-align:left">
      <strong>${escapeHtml(p.system_id)}</strong>
      <p>${escapeHtml(p.name)}</p>
      <div class="comment-meta"><span>Организация: ${escapeHtml(p.organization)}</span><b>${p.comments || 0} замеч.</b></div>
    </button>`).join("");
  bindProjectOpen();
}

function renderProjects() {
  const query = ($("#projectSearch")?.value || "").toLowerCase();
  const filter = $("#statusFilter")?.value || "";
  const filtered = projects.filter(p =>
    (!query || `${p.system_id} ${p.name} ${p.address}`.toLowerCase().includes(query)) &&
    (!filter || p.status === filter)
  );
  $("#projectsTable").innerHTML = filtered.map(p => `
    <tr>
      <td><strong>${escapeHtml(p.system_id)}</strong></td>
      <td><strong>${escapeHtml(p.name)}</strong><br><span>${escapeHtml(p.address)}</span></td>
      <td>${escapeHtml(p.organization)}</td>
      <td>${badge(p.status)}</td>
      <td>${escapeHtml(p.updated_at)}</td>
      <td><button class="row-action project-open" data-project="${p.id}" title="Открыть">→</button></td>
    </tr>`).join("");
  bindProjectOpen();
}

function bindProjectOpen() {
  $$(".project-open").forEach(button => button.addEventListener("click", () => openProject(Number(button.dataset.project))));
}

async function openProject(projectId) {
  selectedProjectId = projectId;
  const project = projects.find(p => p.id === projectId);
  if (!project) return;
  $("#projectDetail").removeAttribute("hidden");
  $("#detailName").textContent = `${project.system_id} — ${project.name}`;
  $("#detailMeta").textContent = `${project.organization} · ${project.status}`;
  await Promise.all([renderDocuments(projectId), renderComments(projectId)]);
  openView("projectDetail");
}

async function renderDocuments(projectId) {
  const documents = await api(`/api/projects/${projectId}/documents`);
  $("#detailDocuments").innerHTML = documents.length ? documents.map(d => `
    <div class="document-row">
      <div class="project-icon">DOC</div>
      <div><strong>${escapeHtml(d.original_name)}</strong><span>Версия ${d.version} · ${d.size_bytes} байт · SHA-256: ${d.sha256.slice(0, 16)}…</span></div>
      <button class="text-button download-document" data-document="${d.id}">Скачать</button>
    </div>`).join("") : `<p style="padding:16px;color:#718087">Документы не загружены</p>`;
  $$(".download-document").forEach(button => button.addEventListener("click", () => {
    window.location.href = `/api/documents/${button.dataset.document}/download`;
  }));
}

async function renderComments(projectId) {
  const comments = await api(`/api/projects/${projectId}/comments`);
  $("#detailComments").innerHTML = comments.length ? comments.map(c => `
    <div class="comment-row">
      <strong>${escapeHtml(c.section_name || "Общее замечание")} · ${escapeHtml(c.status)}</strong>
      <p>${escapeHtml(c.text)}</p>
      <div class="comment-meta"><span>${escapeHtml(c.author)} · ${escapeHtml(c.created_at)}</span><b>${escapeHtml(c.due_date || "")}</b></div>
    </div>`).join("") : `<p style="padding:16px;color:#718087">Замечания отсутствуют</p>`;
}

async function renderJournals() {
  const logs = await api("/api/audit");
  const filter = $("#journalType")?.value || "";
  const filtered = logs.filter(row => !filter || row.action.includes(filter));
  $("#journalList").innerHTML = filtered.map(row => `
    <div class="journal-row"><span>${escapeHtml(row.time)}</span><strong>${escapeHtml(row.action)}</strong><div>${escapeHtml(row.details)}<br><span>${escapeHtml(row.user_name)}</span></div></div>`
  ).join("");
}

async function renderGroups() {
  $("#groupsList").innerHTML = projects.map(p => `
    <div class="person-card"><strong>${escapeHtml(p.system_id)}</strong><span>${escapeHtml(p.name)}</span><br><span>Организация: ${escapeHtml(p.organization)}</span></div>`
  ).join("");
}

async function renderAll() {
  renderDashboard();
  renderProjects();
  await Promise.all([renderGroups(), renderJournals()]);
}

function openView(name) {
  $$(".view").forEach(view => view.classList.remove("active"));
  $$(".nav-item").forEach(button => button.classList.remove("active"));
  $(`#view-${name}`)?.classList.add("active");
  const button = $(`.nav-item[data-view="${name}"]`);
  button?.classList.add("active");
  const titles = { dashboard: "Главная", projects: "Проекты", groups: "Экспертные группы", documents: "Документы", journals: "Журналы", projectDetail: "Экспертное дело" };
  $("#pageTitle").textContent = titles[name] || name;
}

$$(".nav-item").forEach(button => button.addEventListener("click", () => openView(button.dataset.view)));
$$("[data-go]").forEach(button => button.addEventListener("click", () => openView(button.dataset.go)));

const modal = $("#modal");
function openModal() { modal.classList.add("open"); modal.setAttribute("aria-hidden", "false"); }
function closeModal() { modal.classList.remove("open"); modal.setAttribute("aria-hidden", "true"); $("#projectForm").reset(); }
["createProjectBtn", "createProjectBtn2"].forEach(id => $(`#${id}`)?.addEventListener("click", openModal));
$("#closeModal").addEventListener("click", closeModal);
$("#cancelModal").addEventListener("click", closeModal);
modal.addEventListener("click", event => { if (event.target === modal) closeModal(); });

$("#projectForm").addEventListener("submit", async event => {
  event.preventDefault();
  const values = Object.fromEntries(new FormData(event.target).entries());
  try {
    await api("/api/projects", { method: "POST", body: JSON.stringify(values) });
    closeModal();
    await loadProjects();
    openView("projects");
  } catch (error) { alert(error.message); }
});

$("#loginForm").addEventListener("submit", async event => {
  event.preventDefault();
  const values = Object.fromEntries(new FormData(event.target).entries());
  try {
    const loginResult = await api("/api/login", { method: "POST", body: JSON.stringify(values) });
    csrfToken = loginResult.csrf_token || csrfToken;
    await loadMe();
  } catch (error) { $("#loginError").textContent = error.message; }
});

$("#projectSearch").addEventListener("input", renderProjects);
$("#statusFilter").addEventListener("change", renderProjects);
$("#journalType").addEventListener("change", renderJournals);

$("#uploadDocument").addEventListener("change", async event => {
  if (!selectedProjectId || !event.target.files[0]) return;
  const form = new FormData();
  form.append("file", event.target.files[0]);
  form.append("title", event.target.files[0].name);
  try {
    await api(`/api/projects/${selectedProjectId}/documents`, { method: "POST", body: form });
    await renderDocuments(selectedProjectId);
  } catch (error) { alert(error.message); }
  event.target.value = "";
});

$("#commentForm").addEventListener("submit", async event => {
  event.preventDefault();
  if (!selectedProjectId) return;
  const values = Object.fromEntries(new FormData(event.target).entries());
  values.document_id = values.document_id ? Number(values.document_id) : null;
  try {
    await api(`/api/projects/${selectedProjectId}/comments`, { method: "POST", body: JSON.stringify(values) });
    event.target.reset();
    await renderComments(selectedProjectId);
  } catch (error) { alert(error.message); }
});

$("#signConclusion").addEventListener("click", async () => {
  if (!selectedProjectId) return;
  const text = prompt("Текст заключения:");
  if (!text) return;
  try {
    const result = await api(`/api/projects/${selectedProjectId}/conclusion`, {
      method: "POST",
      body: JSON.stringify({ text })
    });
    alert(`Заключение подписано.\nКонтрольная сумма подписи:\n${result.signature_hash}`);
    await loadProjects();
  } catch (error) { alert(error.message); }
});

$("#backupButton").addEventListener("click", async () => {
  try {
    const result = await api("/api/backup", { method: "POST" });
    alert(`Резервная копия создана: ${result.backup}`);
  } catch (error) { alert(error.message); }
});

$("#languageSelect").addEventListener("change", event => applyLanguage(event.target.value));

async function showHealth() {
  try {
    const result = await api("/api/health");
    alert(`${result.status.toUpperCase()}:\n` +
      Object.entries(result.checks).map(([key, value]) => `${key}: ${value}`).join("\n"));
  } catch (error) {
    alert(error.message);
  }
}

document.querySelector(".sidebar-footer").addEventListener("click", showHealth);

const savedLanguage = localStorage.getItem("ncis_language") || "ru";
$("#languageSelect").value = savedLanguage;
applyLanguage(savedLanguage);

loadMe();
