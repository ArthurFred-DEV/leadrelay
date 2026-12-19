# LeadRelay

**API de integração com CRM em C# e SQLite.** Um formulário envia o mesmo cadastro duas vezes, duas pessoas tentam mover o lead ao mesmo tempo e o CRM sai do ar. Como evitar registros duplicados e entregar cada mudança na ordem certa?

LeadRelay grava o lead, a resposta do comando e um evento na mesma transação. Um serviço em segundo plano entrega os eventos por HTTP. A demonstração provoca quatro falhas reais de entrega, reinicia a API e recupera a fila.

**[Explorar a execução gravada no navegador](https://arthurfred-dev.github.io/leadrelay/)** · Selecione as tentativas para inspecionar os intervalos, o bloqueio e o reenvio em ordem. A página estática mostra dados fictícios de uma execução local, sem depender de uma API ativa.

> **English** · A local .NET 8 CRM integration with idempotent commands, optimistic concurrency, a transactional outbox and ordered webhook delivery per lead. Run `dotnet build` followed by `python scripts/demo.py` to watch a failure and recovery scenario.

[![Linha do tempo das quatro falhas até a entrega em ordem](docs/entregas.png)](https://arthurfred-dev.github.io/leadrelay/)

## Inspecionar a gravação

Selecione **Reproduzir** para percorrer os nove registros. Cada etapa fica visível por 3,5 segundos para leitura. O campo `elapsedMs` e os tempos do diagrama mostram quando o script observou cada resultado. As marcas de 1, 2 e 4 segundos indicam a espera programada entre as tentativas.

Use as setas do teclado ou escolha uma etapa no diagrama ou na lista de eventos. **Copiar** coloca o JSON daquele registro na área de transferência. A página também abre diretamente pelo arquivo `docs/index.html`.

## Executar a demonstração

Pré-requisitos: SDK do .NET 8 e, apenas para a demonstração, Python 3.9 ou superior. O receptor HTTP vem no projeto. Nenhum serviço externo é necessário depois de restaurar os pacotes.

```sh
dotnet restore --locked-mode
dotnet build --no-restore
dotnet test --no-build
python scripts/demo.py
```

O [script](scripts/demo.py) sobe o Kestrel em uma porta local livre e cria um banco temporário. Ele verifica as respostas HTTP e encerra com erro se qualquer hipótese falhar. Ao terminar, remove o banco de teste.

Para gerar uma nova gravação, use `python scripts/demo.py --record` e abra [docs/index.html](docs/index.html). O arquivo `docs/trace.js` contém apenas os campos selecionados para exibição. Os tempos representam o instante em que o script observou cada resultado.

| Passo | O que observar |
| --- | --- |
| 1. Reenviar o formulário | A resposta original volta com o mesmo ID e `Idempotency-Replayed: true`. |
| 2. Alterar a etapa | A primeira alteração cria a versão 2. Uma alteração com versão antiga recebe HTTP 409. |
| 3. Derrubar a entrega | O receptor devolve HTTP 503 quatro vezes. As tentativas seguintes aguardam 1, 2 e 4 segundos. |
| 4. Inspecionar a fila | A versão 1 fica em `dead`. A versão 2 permanece em `pending` com zero tentativas. |
| 5. Reiniciar e recuperar | O processo reabre o mesmo SQLite. O replay mantém o ID do evento e libera a versão 2 após a confirmação da versão 1. |

## Experimentar com curl

Em um terminal, inicie a API com o receptor padrão disponível.

```sh
dotnet run --project src/LeadRelay
```

Em outro terminal com Bash, envie um cadastro fictício. Repita o comando para testar a idempotência.

```bash
base=http://127.0.0.1:5084
curl -i "$base/leads" \
  -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: formulario-001' \
  -d '{"name":"Ana Vale","email":"ana@example.org","source":"expo"}'
```

Copie o campo `id` da resposta e informe o valor quando o terminal pedir.

```bash
read -r -p 'ID do lead: ' id
curl -i "$base/leads/$id/stage" \
  -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: contato-001' \
  -d '{"stage":"qualified","expectedVersion":1}'

curl "$base/events?leadId=$id"
curl "$base/mock/receipts"
```

O fluxo comercial permitido é `new → qualified → proposal → won`. De qualquer etapa aberta é possível avançar para `lost`. As etapas `won` e `lost` encerram o fluxo.

## Contrato HTTP

| Método | Rota | Resultado |
| --- | --- | --- |
| POST | `/leads` | Cria a versão 1 com status 201 e cabeçalho `Location`. |
| GET | `/leads?offset=0` | Lista até 50 cadastros, do mais recente ao mais antigo. |
| GET | `/leads/{id}` | Retorna a última versão, ou 404. |
| POST | `/leads/{id}/stage` | Valida `expectedVersion` e retorna o lead atualizado. |
| GET | `/events?state=dead&leadId={id}&offset=0` | Lista até 50 eventos, mais recentes primeiro. Todos os filtros são opcionais. |
| POST | `/events/{id}/replay` | Reabre um evento em `dead` e responde 202. Qualquer outro ID resulta em 409. |
| POST | `/mock/events` | Simula o CRM. Confere a chave do evento e deduplica recebimentos. |
| GET | `/mock/receipts` | Mostra ID, número de chamadas e momento de aceitação dos 50 últimos eventos distintos. |
| GET | `/health` | Indica que a API está respondendo. |

A criação e a alteração de etapa exigem `Idempotency-Key` de 1 a 100 caracteres ASCII, entre letras, dígitos, ponto, hífen e sublinhado. Use uma chave nova por comando. A API compara os dados normalizados e mantém a chave global entre essas rotas. E-mail e origem são convertidos para minúsculas. Um novo cadastro com o mesmo par de e-mail e origem retorna 409.

Erros de domínio usam Problem Details com `title` estável, incluindo `invalid_input`, `key_reused`, `duplicate_lead`, `stale_version` e `invalid_transition`. Ao receber `stale_version`, leia a versão atual antes de decidir se a alteração ainda faz sentido.

## Caminho dos dados

```mermaid
flowchart LR
    A[Formulário] -->|POST + chave| B[API]
    B -->|Transação única| C[(SQLite)]
    C -->|Reserva por 20 s| D[Worker]
    D -->|POST + ID do evento| E[Receptor local]
    E -->|2xx| F[sent]
    E -->|Falha temporária| G[pending]
    G -->|Após atraso| D
    E -->|Falha definitiva| H[dead]
    H -->|Replay explícito| G
```

- **Consistência local.** O [LeadStore](src/LeadRelay/LeadStore.cs) abre uma transação de escrita antes de consultar a chave ou a versão. Se a inserção na outbox falhar, o SQLite desfaz o comando inteiro.
- **Ordenação por lead.** A [outbox](src/LeadRelay/Outbox.cs) reserva apenas um evento cuja sequência anterior já foi entregue. Outros leads podem avançar enquanto um deles aguarda recuperação.
- **Entrega pelo menos uma vez.** Se o receptor confirmar e o processo encerrar antes de gravar a confirmação, a mesma mensagem pode chegar novamente. O receptor precisa deduplicar pelo ID do evento. O [simulador](src/LeadRelay/MockInbox.cs) demonstra essa estratégia com uma chave única.
- **Recuperação.** A reserva dura 20 segundos. Uma nova reserva invalida a anterior. Cada tentativa consome o orçamento de quatro envios, inclusive quando a reserva expira. Falhas de rede, timeout, HTTP 408, 429 ou 5xx permitem nova tentativa. Outros códigos fora de 2xx vão diretamente para `dead`.
- **Inspeção.** Cada evento guarda a fotografia do lead naquela versão. Os estados são `pending`, `sending`, `sent` e `dead`. O campo `lastError` preserva a última falha mesmo após uma entrega bem-sucedida. O replay zera o erro e o contador de tentativas.

O webhook recebe JSON com `id`, `type` (`lead.created` ou `lead.stage_changed`), `occurredAt` em UTC e `lead`. O cabeçalho `Idempotency-Key` repete o ID do evento.

## Configuração local

| Variável de ambiente | Padrão | Finalidade |
| --- | --- | --- |
| `Relay__Port` | `5084` | Porta da API em `127.0.0.1`. |
| `Relay__Database` | `data/leadrelay.db` | Caminho absoluto ou relativo ao diretório de execução. |
| `Relay__Receiver` | `http://127.0.0.1:5084/mock/events` | Receptor HTTP local. Se omitido, acompanha a porta configurada. |
| `Relay__MockFailures` | `0` | Quantas chamadas iniciais por evento recebem 503, de 0 a 100. |

Para provocar falhas manualmente, execute `dotnet run --project src/LeadRelay -- --Relay:MockFailures=4`. Após quatro envios, encontre o ID em `GET /events?state=dead` e faça `POST /events/{id}/replay`. O simulador já terá consumido suas quatro falhas para esse ID.

## Limites e testes

Este laboratório local usa dados fictícios, sem autenticação ou política de expiração. O SQLite mantém cópias do cadastro nos comandos e eventos. A entrega usa um worker sequencial e um destino HTTP fixado na inicialização em `127.0.0.1`, com timeout de cinco segundos e redirecionamentos desativados. Um destino real exigiria controles de acesso, proteção dos dados, retenção e monitoramento da fila.

Os [testes xUnit](tests/LeadRelay.Tests) exercitam o SQLite real, concorrência, rollback causado por falha na outbox, transições, expiração de reservas e classificação de respostas HTTP. Um relógio controlado permite testar os atrasos sem esperar. A [CI](.github/workflows/ci.yml) também executa a demonstração ponta a ponta com HTTP e reinício do processo.

O leitor inclui [DM Sans](docs/fonts/DM-Sans-LICENSE.txt) e [IBM Plex Mono](docs/fonts/plex-mono-license.txt) sob a SIL Open Font License 1.1.
