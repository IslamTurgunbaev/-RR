let projects = [];
let selectedProjectId = null;
const $ = (selector) => document.querySelector(selector);
const $$ = (selector) => [...document.querySelectorAll(selector)];

async function api(path, options = {}) {
  const response = await fetch(path, options);
  const data = await response.json().catch(() => ({}));
  if (!response.ok) throw new Error(data.error || "Ошибка запроса");
  return data;
}

function escapeHtml(value) {
  return String(value ?? "").replace(/[&<>"']/g, char => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#039;"
  })[char]);
}

async function loadMe() {
  try {
    const me = await api("/api/me");
    $("#loginScreen").classList.add("hidden");
    $("#currentUser").textContent = `${me.name} · ${me.role}`;
    await loadProjects();
  } catch {
    $("#loginScreen").classList.remove("hidden");
  }
}

async function loadProjects() {
  projects = await api("/api/projects");
  renderAll();
}

function renderAll() {
  $("#statTotal").textContent = projects.length;
  $("#statReview").textContent = projects.filter(p => p.status === "На рассмотрении").length;
  $("#statDone").textContent = projects.filter(p => p.status === "Заключение готово").length;
  renderProjects();
  renderRecent();
  renderGroups();
  renderDocuments();
  renderJournals();
  renderPortal();
  renderPortalProjects();
}

function renderRecent() {
  $("#recentProjects").innerHTML = projects.slice(0, 6).map(p => `
    <div class="document-row project-open" data-project="${p.id}">
      <strong>${escapeHtml(p.systemId)} — ${escapeHtml(p.name)}</strong>
      <span>${escapeHtml(p.status)} · ${escapeHtml(p.organization)}</span>
    </div>`).join("");
  bindProjectOpen();
}

function renderProjects() {
  const query = ($("#projectSearch").value || "").toLowerCase();
  const filter = $("#statusFilter").value;
  const filtered = projects.filter(p =>
    (!query || `${p.systemId} ${p.name} ${p.address}`.toLowerCase().includes(query)) &&
    (!filter || p.status === filter));
  $("#projectsTable").innerHTML = filtered.map(p => `
    <tr>
      <td>${escapeHtml(p.systemId)}</td>
      <td><strong>${escapeHtml(p.name)}</strong><br>${escapeHtml(p.address)}</td>
      <td>${escapeHtml(p.organization)}</td>
      <td>${escapeHtml(p.status)}</td>
      <td>${escapeHtml(p.updatedAt)}</td>
      <td><button class="row-action project-open" data-project="${p.id}">Открыть</button></td>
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
  $("#detailName").textContent = `${project.systemId} — ${project.name}`;
  $("#detailMeta").textContent = `${project.organization} · ${project.status}`;
  await renderProjectDocuments(projectId);
  await renderProjectComments(projectId);
  openView("projectDetail");
}

async function renderProjectDocuments(projectId) {
  const documents = await api(`/api/projects/${projectId}/documents`);
  $("#detailDocuments").innerHTML = documents.length ? documents.map(d => `
    <div class="document-row">
      <strong>${escapeHtml(d.originalName)}</strong>
      <div>Версия ${d.version} · ${d.sizeBytes} байт · SHA-256: ${escapeHtml(d.sha256)}</div>
      <button class="row-action download-document" data-document="${d.id}">Скачать</button>
    </div>`).join("") : "<p>Документы не загружены</p>";
  $$(".download-document").forEach(button => button.addEventListener("click", () => {
    window.location.href = `/api/documents/${button.dataset.document}/download`;
  }));
}

async function renderProjectComments(projectId) {
  const comments = await api(`/api/projects/${projectId}/comments`);
  $("#detailComments").innerHTML = comments.length ? comments.map(c => `
    <div class="comment-row">
      <strong>${escapeHtml(c.sectionName)} · ${escapeHtml(c.status)}</strong>
      <p>${escapeHtml(c.text)}</p>
      <small>${escapeHtml(c.author)} · ${escapeHtml(c.createdAt)} · до ${escapeHtml(c.dueDate)}</small>
      <select class="comment-status" data-comment="${c.id}">
        <option ${c.status === "Подготовлено" ? "selected" : ""}>Подготовлено</option>
        <option ${c.status === "Направлено" ? "selected" : ""}>Направлено</option>
        <option ${c.status === "Ответ получен" ? "selected" : ""}>Ответ получен</option>
        <option ${c.status === "Принято" ? "selected" : ""}>Принято</option>
        <option ${c.status === "Не принято" ? "selected" : ""}>Не принято</option>
        <option ${c.status === "Закрыто" ? "selected" : ""}>Закрыто</option>
      </select>
    </div>`).join("") : "<p>Замечания отсутствуют</p>";
  $$(".comment-status").forEach(select => select.addEventListener("change", async event => {
    try {
      await api(`/api/comments/${event.target.dataset.comment}/status`, {
        method: "PATCH",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ status: event.target.value })
      });
      await renderProjectComments(projectId);
    } catch (error) { alert(error.message); }
  }));
}

function renderGroups() {
  $("#groupsList").innerHTML = projects.map(p =>
    `<div class="document-row"><strong>${escapeHtml(p.systemId)}</strong> — ${escapeHtml(p.organization)}</div>`).join("");
}

function renderDocuments() {
  $("#documentsList").innerHTML = projects.slice(0, 8).map(p =>
    `<div class="document-row project-open" data-project="${p.id}"><strong>${escapeHtml(p.name)}</strong> — ${escapeHtml(p.status)}</div>`).join("");
  bindProjectOpen();
}

async function renderJournals() {
  try {
    const rows = await api("/api/audit");
    $("#journalList").innerHTML = rows.map(row =>
      `<div class="document-row"><strong>${escapeHtml(row.action)}</strong> · ${escapeHtml(row.time)}<br><small>${escapeHtml(row.userName)} · ${escapeHtml(row.details)}</small></div>`).join("");
  } catch {
    $("#journalList").innerHTML = "<p>Требуется авторизация</p>";
  }

  async function renderPortal() {
    try {
      const queue = await api("/api/portal/queue");
      $("#portalList").innerHTML = queue.length ? queue.map(item => `
        <div class="document-row">
          <strong>${escapeHtml(item.operation)} · ${escapeHtml(item.status)}</strong>
          <div>Проект ${item.projectId} · Корреляция ${escapeHtml(item.correlationId)}</div>
          <small>Попыток: ${item.attempts} · ${escapeHtml(item.updatedAt)}</small>
        </div>`).join("") : "<p>Очередь пуста</p>";
    } catch {
      $("#portalList").innerHTML = "<p>Требуется авторизация</p>";
    }

    function renderPortalProjects() {
      $("#portalProject").innerHTML = projects.map(p =>
        `<option value="${p.id}">${escapeHtml(p.systemId)} — ${escapeHtml(p.name)}</option>`).join("");
    }
  }
}

function openView(name) {
  $$(".view").forEach(view => view.classList.remove("active"));
  $$(".nav-item").forEach(button => button.classList.remove("active"));
  $(`#view-${name}`)?.classList.add("active");
  $(`.nav-item[data-view="${name}"]`)?.classList.add("active");
  const titles = { dashboard: "Главная", projects: "Проекты", groups: "Экспертные группы", documents: "Документы", journals: "Журналы", portal: "Портал", projectDetail: "Экспертное дело" };
  $("#pageTitle").textContent = titles[name];
}

$$(".nav-item").forEach(button => button.addEventListener("click", () => openView(button.dataset.view)));

const modal = $("#modal");
$("#createProjectBtn").addEventListener("click", () => modal.classList.add("open"));
$("#closeModal").addEventListener("click", () => modal.classList.remove("open"));
$("#cancelModal").addEventListener("click", () => modal.classList.remove("open"));

$("#loginForm").addEventListener("submit", async event => {
  event.preventDefault();
  const values = Object.fromEntries(new FormData(event.target).entries());
  try {
    if (typeof NCALayerClient === "undefined")
      throw new Error("Клиент NCALayer не загружен");
    const challengeResponse = await api("/api/auth/challenge", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ login: values.login })
    });
    const client = new NCALayerClient();
    await client.connect();
    const challengeBytes = new TextEncoder().encode(challengeResponse.challenge);
    let challengeBinary = "";
    challengeBytes.forEach(byte => challengeBinary += String.fromCharCode(byte));
    const challengeBase64 = btoa(challengeBinary);
    const ncalayerSignature = await client.basicsSignCMS(
      NCALayerClient.basicsStorageAll,
      challengeBase64,
      NCALayerClient.basicsCMSParamsDetached,
      NCALayerClient.basicsSignerSignAny
    );
    await api("/api/login", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        login: values.login,
        password: values.password,
        challenge: challengeResponse.challenge,
        ncalayerSignature
      })
    });
    await loadMe();
  } catch (error) {
    $("#loginError").textContent = error.message;
  }
});

$("#logoutButton").addEventListener("click", async () => {
  await api("/api/logout", { method: "POST" });
  $("#loginScreen").classList.remove("hidden");
});

$("#projectForm").addEventListener("submit", async event => {
  event.preventDefault();
  const values = Object.fromEntries(new FormData(event.target).entries());
  try {
    await api("/api/projects", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        name: values.name, address: values.address, customer: values.customer,
        designer: values.designer, type: values.type, stage: values.stage
      })
    });
    modal.classList.remove("open");
    event.target.reset();
    await loadProjects();
  } catch (error) { alert(error.message); }
});

$("#projectSearch").addEventListener("input", renderProjects);
$("#statusFilter").addEventListener("change", renderProjects);

$("#portalForm").addEventListener("submit", async event => {
  event.preventDefault();
  const values = Object.fromEntries(new FormData(event.target).entries());
  try {
    await api(`/api/projects/${values.projectId}/portal`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ operation: values.operation, payload: values.payload })
    });
    event.target.reset();
    await renderPortal();
  } catch (error) { alert(error.message); }
});

$("#uploadDocument").addEventListener("change", async event => {
  if (!selectedProjectId || !event.target.files[0]) return;
  const form = new FormData();
  form.append("file", event.target.files[0]);
  try {
    await api(`/api/projects/${selectedProjectId}/documents`, { method: "POST", body: form });
    await renderProjectDocuments(selectedProjectId);
  } catch (error) { alert(error.message); }
  event.target.value = "";
});

$("#commentForm").addEventListener("submit", async event => {
  event.preventDefault();
  if (!selectedProjectId) return;
  const values = Object.fromEntries(new FormData(event.target).entries());
  try {
    await api(`/api/projects/${selectedProjectId}/comments`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        text: values.text, sectionName: values.sectionName,
        normativeBasis: values.normativeBasis, category: values.category,
        dueDate: values.dueDate
      })
    });
    event.target.reset();
    await renderProjectComments(selectedProjectId);
  } catch (error) { alert(error.message); }
});

$("#signConclusion").addEventListener("click", async () => {
  if (!selectedProjectId) return;
  const text = prompt("Текст заключения:");
  if (!text) return;
  if (typeof NCALayerClient === "undefined")
    return alert("Клиент NCALayer не загружен");
  try {
    const client = new NCALayerClient();
    await client.connect();
    const bytes = new TextEncoder().encode(text);
    let binary = "";
    bytes.forEach(byte => binary += String.fromCharCode(byte));
    const payload = btoa(binary);
    const signature = await client.basicsSignCMS(
      NCALayerClient.basicsStorageAll,
      payload,
      NCALayerClient.basicsCMSParamsDetached,
      NCALayerClient.basicsSignerSignAny
    );
    await api(`/api/projects/${selectedProjectId}/conclusion`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ text, ncalayerSignature: signature })
    });
    alert("Заключение подписано через NCALayer.");
    await loadProjects();
  } catch (error) { alert(error.message); }
});

$("#languageSelect").addEventListener("change", event => {
  document.documentElement.lang = event.target.value;
});

loadMe();
