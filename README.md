# DeskInk

[![CI](https://github.com/isaquegozzi/deskind/actions/workflows/ci.yml/badge.svg)](https://github.com/isaquegozzi/deskind/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/isaquegozzi/deskind?label=release)](https://github.com/isaquegozzi/deskind/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

Transforma um tablet Android com caneta em uma mesa digital de baixa latência para Windows, com protocolo binário próprio, suporte a pressão e inclinação, preservação de proporção (*aspect ratio*), overlay de desenho sobre qualquer tela e transporte via **USB/ADB** ou **LAN autenticada**.

**Stack:** Kotlin (Android SDK 36, sem Compose/AndroidX) · C# / .NET 10 (WinForms, P/Invoke Win32/GDI+) · Protocolo binário (`DSKI`) + HMAC-SHA-256 · Inno Setup 6 · GitHub Actions CI/Release

<!-- Após gravar o GIF seguindo docs/demo-gif-script.md, salve em docs/assets/demo.gif e descomente a linha abaixo:
![Demonstração do DeskInk v1.0](docs/assets/demo.gif)
-->

---

## Download direto (v1.0.0)

Baixe os binários prontos na página de [**Releases do GitHub**](https://github.com/isaquegozzi/deskind/releases/latest) (gerados automaticamente pelo GitHub Actions):

| Plataforma | Arquivo | Quando escolher |
| :--- | :--- | :--- |
| **Windows 10/11 x64** | [`DeskInk-Setup-1.0.0-win-x64.exe`](https://github.com/isaquegozzi/deskind/releases/download/v1.0.0/DeskInk-Setup-1.0.0-win-x64.exe) | **Recomendado** — instalador Inno Setup sem exigir privilégios de administrador (inclui o APK) |
| **Windows 10/11 x64 (Portátil)** | [`DeskInk-1.0.0-win-x64.zip`](https://github.com/isaquegozzi/deskind/releases/download/v1.0.0/DeskInk-1.0.0-win-x64.zip) | Sem instalação: extraia e abra `DeskInk.exe` (inclui o APK e guia offline) |
| **Android 8.0+ (Tablet com caneta)** | [`DeskInk-Android-1.0.0.apk`](https://github.com/isaquegozzi/deskind/releases/download/v1.0.0/DeskInk-Android-1.0.0.apk) | Download direto no tablet para instalação (*sideload*) |
| **Integridade** | [`SHA256SUMS.txt`](https://github.com/isaquegozzi/deskind/releases/download/v1.0.0/SHA256SUMS.txt) | Hashes SHA-256 de todos os artefatos da release |

### Início rápido (3 passos)

1. **Windows:** instale com `DeskInk-Setup-1.0.0-win-x64.exe` (ou extraia o ZIP e abra `DeskInk.exe`). Permita no Firewall do Windows para **redes privadas**.
2. **Android:** instale `DeskInk-Android-1.0.0.apk` no tablet.
3. **Conecte:**
   - **USB/ADB (padrão, menor latência):** com a Depuração USB ativa e `adb` no `PATH`, conecte o cabo, clique em **Preparar USB** na janela do PC e toque em **Conectar USB** no tablet.
   - **LAN (opt-in com autenticação mútua):** clique em **Ativar LAN** e depois em **Gerar PIN** na janela do PC (PIN de uso único válido por 2 min). No tablet, toque em **Conexão > Buscar PCs na rede**, digite o PIN `XXXX-XXXX` exibido no PC e toque em **Conectar LAN** (nas próximas vezes o tablet reconecta com sua chave criptográfica ECDSA P-256 sem precisar de novo PIN).

Guia completo e solução de problemas em [`docs/install-and-troubleshooting.md`](docs/install-and-troubleshooting.md).

---

## Principais recursos

- **Captura de caneta no Android:** leitura de pontos históricos e atuais da stylus (`MotionEvent`) com *unbuffered dispatch* de baixa latência, descartando mouse externo, com modos **Cursor**, **Scroll**, **Caneta**, **Overlay**, **Marca-texto** e **Borracha**.
- **Preservação de proporção (*aspect ratio*) e região ativa:** evita distorção do traço quando tablet e monitor têm formatos diferentes (ex.: tablet 16:10 em monitor 16:9, ultrawide 21:9 ou vertical 9:16):
  - **Preencher tela:** usa 100% do tablet em 100% da região do monitor.
  - **Preservar proporção (barras no tablet):** cobre 100% do monitor mantendo proporção 1:1 com guia visual de letterbox/pillarbox na superfície do tablet.
  - **Preservar proporção (barras no monitor):** usa 100% do tablet encaixado proporcionalmente dentro da região do monitor (alinhamento *Centro*, *Início* ou *Fim*).
  - **Região ativa do monitor:** escolha entre *Monitor inteiro*, *Metade esquerda*, *Metade direita*, *Centro 80%* ou área personalizada (`X%`, `Y%`, `L%`, `A%`), aplicada de forma consistente em **Cursor**, **Caneta Windows** e **Overlay**.
- **Host nativo no Windows sem dependências NuGet:** injeção direta via APIs Win32 (`CreateSyntheticPointerDevice`, `InjectSyntheticPointerInput`, `SendInput`), overlay global por monitor usando GDI+ (`UpdateLayeredWindow`) e interface gráfica com código LAN, IPv4 local, botão **Preparar USB** e diagnóstico copiável.
- **Reconexão estável USB/LAN:** heartbeat periódico, detecção rápida de queda, reconexão automática com backoff exponencial no Android e *failsafe* determinístico (*watchdog* + neutralização) que impede cliques ou traços presos.
- **Protocolo binário de baixa latência:** cabeçalho little-endian de 32 bytes (`DSKI`), lotes `INPUT_BATCH` (até 32 amostras de 24 bytes com pressão, inclinação, orientação e distância) e autenticação **HMAC-SHA-256** na LAN com pareamento TLS.
- **Contrato testado nas duas plataformas:** vetor de teste binário compartilhado (`protocol/test-vectors/input-batch-v1.hex`) validado byte a byte em JUnit 4 (Android) e C# (`Core.Tests`) + testes automatizados de protocolo/reconexão no GitHub Actions.

---

## Benchmarks de latência

Medições de captura no tablet até decodificação no host (detalhes em [`docs/transport-performance.md`](docs/transport-performance.md)):

| Transporte | p50 | p95 | p99 | Perdas |
| :--- | :---: | :---: | :---: | :---: |
| **USB / ADB (`adb reverse`)** | 3,11 ms | 7,93 ms | 10,00 ms | 0 |
| **LAN autenticada** | 2,62 ms | 6,98 ms | 10,40 ms | 0 |

<sub>Medição de transporte/decodificação (não inclui latência *pen-to-photon* do display).</sub>

---

## Estrutura do projeto

```text
apps/android/   # App Kotlin (captura de stylus, guia de proporção, protocolo binário, USB/LAN e auto-reconexão)
apps/windows/   # Solução C#/.NET 10 (Core, Overlay, WindowsHost, Core.Tests, InputSimulator)
protocol/       # Vetor de teste binário compartilhado entre Android e Windows
scripts/        # Scripts PowerShell de build, dev USB, testes e empacotamento (ZIP + Inno Setup)
docs/           # Arquitetura, protocolo, ADRs, segurança, roteiro de GIF e evidências (M0–M9)
```

---

## Como compilar e testar localmente

### Requisitos

- Windows 10/11 x64, **.NET 10 SDK**, **JDK 17**, **Android SDK (Platform 36 / Build Tools 36.0.0)** e **ADB** no `PATH`
- Tablet Android 8.0+ com caneta (testado em Samsung SM-X400 / S Pen)

### Build e testes completos

```powershell
# Compilar e rodar todos os testes (Android JUnit 4 + C# Core.Tests + vetor compartilhado + InputSimulator)
./scripts/test-all.ps1

# Build + instalação + execução via USB
./scripts/dev-usb.ps1 -Device <serial-adb>
```

### Rodar o host pela linha de comando (opcional)

```powershell
dotnet run --project apps/windows/DeskInk.WindowsHost -- --enable-all --ui
# Para ativar LAN via CLI (opt-in) e opcionalmente abrir janela de pareamento (PIN de 2 min):
dotnet run --project apps/windows/DeskInk.WindowsHost -- --enable-all --enable-lan --pair-lan --ui
```

Flags opcionais de mapeamento: `--monitor N`, `--aspect-mode stretch|fit-tablet|fit-monitor`, `--aspect-align center|start|end`, `--region x,y,w,h` (em `%`).

### Empacotamento e Release automática (`v*`)

Para gerar localmente o instalador Windows, o pacote portátil ZIP, o APK e o arquivo `SHA256SUMS.txt` (requer Inno Setup 6):

```powershell
./scripts/package-mvp.ps1 -Version 1.0.0 -Force
```

No GitHub Actions, o workflow [`.github/workflows/release.yml`](.github/workflows/release.yml) executa toda a suíte de testes e publica os artefatos automaticamente ao criar uma tag `v*` (por exemplo `git tag -a v1.0.0 -m "Release v1.0.0" && git push origin v1.0.0`). Os quatro secrets de assinatura Android (`ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS` e `ANDROID_KEY_PASSWORD`) são obrigatórios: builds de release falham fechados (*fail-closed*) se algum estiver ausente e nunca assinam um APK de release com a chave `debug`.

---

## Licença

[MIT](LICENSE)
