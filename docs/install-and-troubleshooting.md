# Instalação e uso do DeskInk 1.0.0

Pacote para **Windows 10/11 x64** e **Android 8.0+** (tablet com caneta). O aplicativo Android pode ser instalado diretamente via APK (*sideload*).

## Instalar

### Opção 1 — Instalador Windows (recomendado)

1. Execute `DeskInk-Setup-1.0.0-win-x64.exe` (não exige privilégios de administrador).
2. Abra o **DeskInk** pelo Menu Iniciar.
3. Se o Firewall do Windows perguntar, permita o DeskInk em **redes privadas**.
4. Instale `DeskInk-Android-1.0.0.apk` no tablet Android (também copiado para a pasta de instalação do PC) e autorize a instalação de fontes desconhecidas quando solicitado.

### Opção 2 — Pacote portátil (ZIP)

1. Extraia todo o conteúdo de `DeskInk-1.0.0-win-x64.zip` para uma pasta no PC.
2. Abra `DeskInk.exe` e permita no Firewall do Windows para **redes privadas**.
3. Copie e instale `DeskInk-Android-1.0.0.apk` no tablet.

## Conectar por LAN

1. Deixe o PC e o tablet na mesma rede Wi-Fi.
2. Na janela do **DeskInk** no PC, observe o **IPv4** e o **Código LAN (`XXXX-XXXX`)**.
3. No app do tablet, toque em **Conexão > Buscar PCs na rede**.
4. Escolha o PC, confira e digite o código `XXXX-XXXX` exibido no PC e toque em **Conectar LAN**.
5. Nas próximas conexões o certificado confiável fica salvo no tablet e o código não é solicitado novamente.

Se a busca automática não localizar o PC, informe manualmente o IPv4 exibido na janela do Windows. O DeskInk usa **TCP 27185** e **UDP 27186–27187** somente na rede local.

## Conectar por USB/ADB

1. Instale o Android SDK Platform Tools e confirme que `adb` está no `PATH` (ou em `%LOCALAPPDATA%\Android\Sdk\platform-tools`).
2. Ative **Opções do desenvolvedor > Depuração USB** no tablet.
3. Conecte o cabo USB, aceite a autorização RSA no tablet e clique em **Preparar USB** na janela do DeskInk no PC.
4. No tablet, toque em **Conexão > Conectar USB**.

O DeskInk aplica automaticamente os dois túneis `adb reverse` (`27183` e `27184`) quando há exatamente um dispositivo autorizado. Não use `adb forward`.

## Proporção (*Aspect Ratio*) e Região Ativa

Quando o tablet e o monitor possuem proporções diferentes (por exemplo, tablet 16:10 em monitor 16:9, ultrawide 21:9 ou monitor vertical), configure na seção **PROPORÇÃO E REGIÃO ATIVA** do Windows ou em **Ajustes** no tablet:

- **Preencher tela (esticar):** cobre toda a área do monitor usando toda a superfície do tablet.
- **Preservar proporção (barras no tablet):** mantém proporção 1:1 sem distorcer círculos e alcança 100% da região ativa do monitor; o tablet exibe barras discretas delimitando a área ativa.
- **Preservar proporção (barras no monitor):** usa 100% da superfície do tablet e encaixa a área proporcional dentro do monitor (letterbox/pillarbox configurável com alinhamento *Centro*, *Início* ou *Fim*).
- **Região ativa do monitor:** restrinja o desenho ao monitor inteiro, metade esquerda, metade direita, centro 80% ou uma área personalizada em percentual (`X%`, `Y%`, `L%`, `A%`).

## Controles no tablet

- **Cursor** move, clica e arrasta; **Scroll** mantém a rolagem pela caneta ativa.
- **Caneta** usa a caneta sintética do Windows com pressão e inclinação.
- **Overlay**, **Marca** e **Apagar** desenham diretamente sobre qualquer janela do monitor selecionado.
- **Monitor** alterna o monitor alvo em setups multimonitor.
- **Atalhos** envia comandos fixos de produtividade e mídia (copiar, colar, buscar, página, play/pausa, volume).
- **Ajustes** controla proporção, alinhamento, região do monitor, auto-reconexão, gesto de dois dedos e modo de baixa latência.
- Toque na linha de status abaixo de **DeskInk** para abrir o painel de diagnóstico.

## Solução de problemas

**Conecta, mas a caneta não desenha / não move nada**

- Confirme se o modo escolhido no tablet corresponde ao app alvo (use **Caneta** para OneNote, Krita, Photoshop, Whiteboard; use **Cursor** para navegar janelas).
- Em LAN, desative temporariamente VPNs e confirme que o executável está liberado no Firewall em redes privadas.
- Caso o *watchdog* libere a caneta após micro-oscilação de Wi-Fi, basta levantar e encostar a ponta novamente; se a queda persistir, a **Auto-reconexão** retoma a sessão automaticamente.

**Erro de conexão na LAN (`PC não acessível` ou `Tempo esgotado`)**

- Confira o IPv4 exibido na janela do DeskInk no Windows.
- Libere `DeskInk.exe` no Firewall do Windows para redes privadas (TCP 27185, UDP 27186–27187).

**USB não conecta**

- Clique em **Preparar USB** na janela do DeskInk no Windows e confira a mensagem exibida.
- Execute `adb devices -l`; o estado precisa ser `device` (não `unauthorized`).

**Diagnóstico e logs**

- Clique em **Copiar diagnóstico** na janela do DeskInk no Windows para copiar um resumo técnico seguro (sem segredos).
- Erros inesperados no Windows são gravados em `%LOCALAPPDATA%\DeskInk\deskink.log`.
