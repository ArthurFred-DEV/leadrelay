"use strict";

// The nine stops are observations made by scripts/demo.py. Playback gives each
// one reading time. Neither the drawing nor its animation represents latency.
const steps = [
  {
    label: "Cadastro criado", data: trace.create,
    title: "Dois envios, um cadastro",
    text: "O formulário enviou o cadastro duas vezes com a mesma chave de idempotência. A API devolveu a primeira resposta e gravou um único evento."
  },
  {
    label: "Lead qualificado", data: trace.advance,
    title: "A qualificação criou a versão 2",
    text: "Outra solicitação ainda tentava alterar a versão 1. A API detectou a versão antiga, respondeu com HTTP 409 e manteve a qualificação já gravada."
  },
  ...trace.attempts.map(attempt => {
    const seconds = 2 ** (attempt.number - 1);
    const wait = seconds === 1 ? "1 segundo" : seconds + " segundos";
    return {
      label: "Tentativa " + attempt.number,
      code: attempt.error.replace("_", " ").toUpperCase(),
      kind: "failed",
      data: attempt,
      title: "Tentativa " + attempt.number + " de " + trace.attempts.length,
      text: attempt.state === "dead"
        ? "O CRM recusou o cadastro pela quarta vez. A fila marcou o evento como dead e suspendeu os envios automáticos. Agora é preciso pedir o reenvio."
        : "O receptor simulou uma indisponibilidade do CRM. A fila manteve o cadastro pendente e programou outra tentativa para dali a " + wait + ". A espera dobra a cada falha."
    };
  }),
  {
    label: "Qualificação em espera", data: trace.blocked, kind: "blocked",
    title: "A versão 2 aguardou na fila",
    text: "O CRM ainda precisava receber o cadastro. A fila manteve a qualificação pendente, com zero tentativas de envio. A fila ainda podia processar outros leads."
  },
  {
    label: "API reiniciada", data: trace.restart,
    title: "A fila resistiu ao reinício",
    text: "O script reiniciou a API com o receptor disponível. Ao reabrir o mesmo banco SQLite, a API encontrou o cadastro que aguardava reenvio e a qualificação pendente."
  },
  {
    label: "Entregas confirmadas", data: trace.delivered, kind: "delivered",
    title: "Dois eventos na ordem certa",
    text: "O script solicitou o reenvio do cadastro com o ID original. Na quinta chamada, o CRM aceitou a versão 1. Só então a fila enviou a versão 2, que o CRM aceitou de primeira."
  }
];

const get = id => document.getElementById(id);
const seconds = ms => (ms / 1000).toFixed(3).replace(".", ",") + " s";
const count = value => String(value).padStart(2, "0");

function fragment(tag, content, className = "") {
  const element = document.createElement(tag);
  element.className = className;
  element.textContent = content;
  return element;
}

steps.forEach((step, index) => {
  const button = fragment("button", "", step.kind);
  button.type = "button";
  button.dataset.index = index;
  button.append(fragment("b", count(index + 1)), fragment("span", step.label));
  if (step.code) button.append(fragment("small", step.code));
  button.append(fragment("time", seconds(step.data.elapsedMs)));
  get("tabs").append(button);
});

for (const node of document.querySelectorAll(".fail")) {
  const stamp = seconds(steps[node.dataset.index].data.elapsedMs);
  node.append(fragment("time", stamp));
}

function showJSON(data) {
  const record = get("record");
  record.replaceChildren();
  const json = JSON.stringify(data, null, 2);
  const parts = json.split(/("(?:\\.|[^"\\])*":?|\b(?:true|false|null|\d+)\b)/g);
  for (const [i, part] of parts.entries()) {
    if (i % 2 === 0) record.append(part);
    else {
      const kind = part.endsWith(":") ? "key" : part.startsWith('"') ? "string" : "value";
      record.append(fragment("span", part, kind));
    }
  }
}

get("duration").textContent = seconds(trace.delivered.elapsedMs);
let current;
let timer;
let paused = false;
let copyReset;
const copyText = get("copy").querySelector("span");

function select(index) {
  if (!steps[index]) return;
  current = index;
  const step = steps[index];
  get("counter").textContent = count(index + 1) + " / " + count(steps.length);
  get("time").textContent = "T + " + seconds(step.data.elapsedMs);
  get("headline").textContent = step.title;
  if (step.code) get("headline").append(fragment("span", step.code));
  get("explanation").textContent = step.text;
  copyText.textContent = "Copiar";
  showJSON(step.data);
  get("prev").disabled = index === 0;
  get("next").disabled = index === steps.length - 1;
  for (const button of document.querySelectorAll("[data-index]")) {
    button.setAttribute("aria-pressed", Number(button.dataset.index) === index);
  }
  if (index === steps.length - 1) stop();
}

function stop(allowResume = false) {
  clearInterval(timer);
  paused = allowResume;
  timer = undefined;
  get("play").setAttribute("aria-pressed", "false");
  get("play").querySelector("span").textContent = paused ? "Continuar" : "Reproduzir";
}

function jump(index) {
  if (!steps[index]) return;
  stop(true);
  select(index);
}

get("play").addEventListener("click", () => {
  if (timer) return stop(true);
  if (!paused) select(0);
  get("play").setAttribute("aria-pressed", "true");
  get("play").querySelector("span").textContent = "Pausar";
  timer = setInterval(() => select(current + 1), 3500);
});

for (const button of document.querySelectorAll("[data-index]")) {
  button.addEventListener("click", () => {
    jump(Number(button.dataset.index));
    if (button.parentNode === get("tabs") && matchMedia("(max-width:860px)").matches) {
      document.querySelector(".body").scrollIntoView({block: "nearest"});
    }
  });
}
get("prev").addEventListener("click", () => jump(current - 1));
get("next").addEventListener("click", () => jump(current + 1));
document.addEventListener("keydown", event => {
  if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
  if (event.key === "ArrowLeft") jump(current - 1);
  if (event.key === "ArrowRight") jump(current + 1);
});
document.addEventListener("visibilitychange", () => {
  if (document.hidden && timer) stop(true);
});

get("copy").addEventListener("click", async () => {
  const index = current;
  try {
    await navigator.clipboard.writeText(get("record").textContent);
    if (current === index) copyText.textContent = "Copiado";
  } catch {
    const selection = document.getSelection();
    selection.selectAllChildren(get("record"));
    copyText.textContent = "Copie a seleção";
  }
  clearTimeout(copyReset);
  copyReset = setTimeout(() => { copyText.textContent = "Copiar"; }, 2200);
});

select(2);
