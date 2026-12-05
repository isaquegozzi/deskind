# DeskInk

Transforma um tablet Android com caneta em uma mesa digital de baixa latência para Windows, com protocolo binário próprio, suporte a pressão, overlay de desenho sobre qualquer tela e transporte via **USB/ADB** ou **LAN autenticada**.

**Stack:** Kotlin (Android SDK 36, sem Compose/AndroidX) · C# / .NET 10 (WinForms, P/Invoke Win32/GDI+) · Protocolo binário + HMAC-SHA-256 · Inno Setup · GitHub Actions CI

---

## Principais recursos

- **Captura de caneta no Android:** leitura de pontos históricos e atuais da stylus (`MotionEvent`), descartando mouse externo para evitar conflito, com modos **Cursor**, **Scroll**, **Caneta**, **Overlay**, **Marca-texto** e **Borracha**.
- **Host nativo no Windows sem dependências NuGet:** injeção direta via APIs Win32 (`CreateSyntheticPointerDevice`, `InjectSyntheticPointerInput`, `SendInput`) e overlay global por monitor usando GDI+ (`UpdateLayeredWindow`).
- **Protocolo binário de baixa latência:** cabeçalho little-endian de 32 bytes (`DSKI`), lotes `INPUT_BATCH` (até 32 amostras de 24 bytes com pressão, inclinação, orientação e distância) e autenticação **HMAC-SHA-256** na LAN com pareamento TLS.
- **Contrato testado nas duas plataformas:** vetor de teste binário compartilhado (`protocol/test-vectors/input-batch-v1.hex`) validado byte a byte em JUnit 4 (Android) e C# (`Core.Tests`).
- **Múltiplos monitores e atalhos:** troca de monitor alvo, atalhos fixos de produtividade/mídia e painel de diagnóstico em tempo real.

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
apps/android/   # App Kotlin (captura de stylus, protocolo binário, USB/LAN e diagnóstico)
apps/windows/   # Solução C#/.NET 10 (Core, Overlay, WindowsHost, Core.Tests, InputSimulator)
protocol/       # Vetor de teste binário compartilhado entre Android e Windows
scripts/        # Scripts PowerShell de build, dev USB, testes e empacotamento
docs/           # Arquitetura, protocolo, ADRs, segurança e evidências de marcos (M0–M9)
```

---

## Como compilar e executar

### Requisitos

- Windows 10/11 x64, **.NET 10 SDK**, **JDK 17**, **Android SDK (Platform 36)** e **ADB** no `PATH`
- Tablet Android 8.0+ com caneta (testado em Samsung SM-X400 / S Pen)

### Build e execução rápida (USB)

```powershell
# Compilar Android e Windows
./scripts/build-android.ps1
./scripts/build-windows.ps1

# Build + instalação + execução via USB
./scripts/dev-usb.ps1 -Device <serial-adb>
```

### Rodar o host (USB + LAN)

```powershell
dotnet run --project apps/windows/DeskInk.WindowsHost -- --enable-all --enable-lan
```

Para uso manual via USB, configure o túnel reverso antes de conectar no app:

```powershell
adb reverse tcp:27183 tcp:27183
adb reverse tcp:27184 tcp:27184
```

### Empacotamento (Inno Setup 6)

```powershell
./scripts/package-mvp.ps1
```

---

## Estado atual e próximos passos

MVP 0.1.0 (marcos M0–M9) concluído com testes em ambas as plataformas e pipeline CI no Windows. Próximos passos:

- Ajuste de proporção (*aspect ratio*) quando tablet e monitor têm formatos diferentes.
- Assinatura de release para o APK e o instalador Windows.
- Medição completa *pen-to-photon* e ensaio prolongado de bateria.

## Licença

[MIT](LICENSE)
