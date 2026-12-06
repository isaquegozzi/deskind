# Segurança

## Ativos e fronteiras

O host pode injetar mouse, teclado e caneta, portanto input não autorizado equivale
a controle local. Fronteiras: app Android, cabo/ADB, LAN, listeners Windows,
configurações e logs.

## Ameaças principais

- emissor LAN não pareado injeta input;
- replay/duplicação deixa botões ou pen presos;
- pacote malformado causa alocação, crash ou estado inválido;
- serviço escuta interfaces indevidas no modo ADB;
- segredo aparece em log/configuração;
- shortcut executa processo/script arbitrário;
- downgrade de versão remove validações.

## Controles

- ADB listeners fazem bind somente em loopback por padrão; o tunnel é configurado
  para serial explícito.
- Listeners LAN (`0.0.0.0:27185-27187`) ficam **desativados por padrão** tanto no
  modo GUI quanto no modo headless, exigindo opt-in explícito (`--enable-lan` ou
  botão **Ativar LAN**).
- Handshake sempre negocia versão e session id aleatório. O modo ADB confia na
  autorização do ADB para o transporte, mas mantém validação e lifecycle.
- LAN exige autenticação criptográfica mútua sobre TLS 1.2/1.3: o cliente possui
  chave persistente ECDSA P-256 (`AndroidKeyStore`) e assina um desafio/nonce
  fresco de 32 bytes do host. Novos dispositivos exigem aprovação explícita no
  host por PIN aleatório de uso único (TTL de 2 min, comparação em tempo
  constante sobre prova PBKDF2-HMAC-SHA256 vinculada ao certificado TLS e nonce,
  invalidado após 5 tentativas incorretas). Reconexões autenticam somente chaves
  públicas previamente pareadas e revogáveis no host.
- Peers não autenticados nunca podem encerrar ou assumir uma sessão LAN ativa,
  mesmo após inatividade prolongada.
- Mensagens UDP de input LAN são autenticadas por HMAC-SHA-256 (tag de 16 bytes
  verificada em tempo constante) com segredo aleatório de 32 bytes por sessão.
- Builds de release Android falham fechados (*fail-closed*) se as credenciais de
  assinatura de release estiverem ausentes; a chave `debug` nunca é usada em release.
- Parser aplica limites antes de alocar, rejeita NaN/Infinity/flags reservadas,
  valida tag em tempo constante quando aplicável e nunca injeta pacote inválido.
- Disconnect/timeout/cancel libera pen, mouse buttons e modifiers.
- Segredos e PINs de pareamento não entram em logs nem em diagnósticos copiáveis.
- Atalhos são combinações declarativas allowlisted; sem shell/process execution.

## Pendências por gate

M2 fará fuzz/malformed packet tests e formalizará a state machine. M6 escolherá o
fluxo de pairing, armazenamento seguro e autenticação LAN após threat-model review.
Criptografia de transporte no ADB não será adicionada sem ameaça demonstrada.
