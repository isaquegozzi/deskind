# Roteiro para gravação do GIF de demonstração (DeskInk v1.0)

Objetivo: um GIF curto (**15–20 segundos**, `< 5 MB`, `960px` de largura, `20–24 fps`) que mostre imediatamente o valor do DeskInk para quem abre o `README.md`.

## Preparação (2 minutos)

1. **Enquadramento:** posicione a câmera (celular em tripé/suporte lateral ou câmera de cima em ângulo de ~35°) enquadrando **o tablet em primeiro plano** e **o monitor do Windows ao fundo**, de modo que o movimento da caneta e o traço na tela apareçam juntos sem cortes.
2. **Tela do Windows:** abra um canvas escuro ou limpo (ex.: Krita, OneNote, Excalidraw ou Microsoft Whiteboard) ocupando o monitor principal, com a janela do **DeskInk 1.0** visível em um canto secundário (ou em metade da tela usando **Região ativa: Metade direita**).
3. **Configuração no DeskInk:**
   - Conecte via **USB** ou **LAN** (deixe o status `● Conectado` visível).
   - Ative **Proporção: Preservar proporção (barras no tablet)** para que a borda guia fique visível no tablet.
   - Deixe o modo **Caneta** selecionado no início.

## Roteiro cena a cena (18 segundos)

| Tempo | Ação | O que o espectador percebe |
| :--- | :--- | :--- |
| **0–4 s** | Aproxime a caneta em *hover* (mostrando o cursor acompanhando instantaneamente no monitor) e desenhe um **círculo perfeito** dentro da área proporcional do tablet. | Baixa latência + **zero distorção de proporção** (círculo no tablet = círculo perfeito no monitor). |
| **4–10 s** | Escreva **"DeskInk"** ou faça 2–3 traços variando a força da mão (leve → forte → leve) no app de desenho. | **Sensibilidade à pressão** real via caneta sintética nativa do Windows. |
| **10–15 s** | Toque em **Marca** (Overlay) na barra lateral do tablet e circule/destaque um trecho de código ou PDF aberto no Windows; depois dê um **toque com dois dedos** para desfazer. | **Overlay global** sobre qualquer janela + gesto rápido de desfazer. |
| **15–18 s** | Mantenha o quadro estável 2 segundos mostrando o resultado final e o status conectado no host Windows. | Acabamento limpo antes do loop do GIF. |

## Conversão para GIF leve e nítido (`ffmpeg`)

Depois de transferir o vídeo gravado (`demo.mp4`), corte o trecho exato e gere o GIF com paleta otimizada (`palettegen` + `paletteuse`):

```bash
# Exemplo: corta de 00:02 a 00:19 (17s), redimensiona para 960px de largura a 20 fps
ffmpeg -ss 00:02 -t 17 -i demo.mp4 \
  -vf "fps=20,scale=960:-1:flags=lanczos,split[s0][s1];[s0]palettegen=max_colors=128:stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle" \
  -loop 0 docs/assets/demo.gif
```

Dicas rápidas:
- Se o arquivo ficar acima de **5 MB**, reduza `scale=960:-1` para `scale=800:-1` ou `fps=20` para `fps=15`.
- No Windows sem `ffmpeg`, o **ScreenToGif** (exportação com codificador FFmpeg ou quantizador Octree, 20 fps, 800–960px) gera o mesmo resultado.
- Salve o arquivo final em `docs/assets/demo.gif`, descomente a linha `![Demonstração do DeskInk v1.0](docs/assets/demo.gif)` no `README.md` e faça o commit.
