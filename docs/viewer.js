"use strict";

const steps = [
  {
    tab: "Cadastro", data: trace.create, title: "Dois envios, um cadastro",
    text: "O formulário enviou o mesmo comando duas vezes. A chave de idempotência permitiu à API devolver a resposta original, sem gerar um segundo evento."
  },
  {
    tab: "Versão", data: trace.advance, title: "Uma mudança de cada vez",
    text: "A qualificação criou a versão 2 do lead. Outra solicitação ainda esperava a versão 1. A API respondeu com HTTP 409 e preservou a alteração já gravada."
  },
  ...trace.attempts.map(attempt => {
    const seconds = 2 ** (attempt.number - 1);
    const wait = seconds === 1 ? "1 segundo" : seconds + " segundos";
    return {
      tab: "Tentativas", data: attempt,
      title: "Tentativa " + attempt.number + " de 4 · " + attempt.error.replace("_", " ").toUpperCase(),
      text: attempt.state === "dead"
        ? "A quarta falha esgotou o limite de tentativas. A fila marcou o cadastro como dead e interrompeu os envios automáticos até uma intervenção explícita."
        : "O receptor local simulou uma indisponibilidade do CRM. A fila manteve o evento pendente e programou a próxima tentativa para dali a " + wait + ". O intervalo dobra a cada nova falha."
    };
  }),
  {
    tab: "Espera", data: trace.blocked, title: "A qualificação ficou na fila",
    text: "Sem confirmação do cadastro, o envio da versão 2 poderia deixar o CRM inconsistente. Por isso, a fila manteve essa versão pendente, com zero tentativas. Outros leads poderiam seguir normalmente."
  },
  {
    tab: "Reinício", data: trace.restart, title: "A fila sobreviveu ao reinício",
    text: "O script encerrou o processo e iniciou outro com o receptor disponível. Ao reabrir o mesmo banco SQLite, a API encontrou a versão 2 e o evento que aguardava reenvio."
  },
  {
    tab: "Entrega", data: trace.delivered, title: "Dois eventos na ordem certa",
    text: "O script solicitou o reenvio do cadastro com o ID original. Na quinta chamada o receptor aceitou a versão 1. Só então a versão 2 foi enviada, com sucesso na primeira chamada."
  }
];

const get = id => document.getElementById(id);
const seconds = ms => (ms / 1000).toFixed(3).replace(".", ",") + " s";
const count = value => String(value).padStart(2, "0");
const tabs = [...new Set(steps.map(step => step.tab))];
for (const tab of tabs) {
  const button = document.createElement("button");
  button.type = "button";
  button.textContent = tab;
  button.dataset.index = steps.findIndex(step => step.tab === tab);
  get("tabs").append(button);
}

get("duration").textContent = seconds(trace.delivered.elapsedMs);
let current;
function select(index) {
  current = index;
  const step = steps[index];
  get("counter").textContent = count(index + 1) + " / " + count(steps.length);
  get("time").textContent = "T + " + seconds(step.data.elapsedMs);
  get("headline").textContent = step.title;
  get("explanation").textContent = step.text;
  get("record").textContent = JSON.stringify(step.data, null, 2);
  get("prev").disabled = index === 0;
  get("next").disabled = index === steps.length - 1;
  for (const button of document.querySelectorAll("[data-index]")) {
    const active = button.parentElement.id === "tabs"
      ? button.textContent === step.tab
      : Number(button.dataset.index) === index;
    button.setAttribute("aria-pressed", String(active));
  }
}
for (const button of document.querySelectorAll("[data-index]")) {
  button.addEventListener("click", () => select(Number(button.dataset.index)));
}
get("prev").addEventListener("click", () => select(current - 1));
get("next").addEventListener("click", () => select(current + 1));
select(2);
