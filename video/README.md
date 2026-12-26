# Knot 结记 · 90 秒项目讲解视频（可编辑工程）

横版 16:9 / 1920×1080 / 30fps / 90.0s / H.264 + AAC，附 `subtitles.srt`。
风格：深色科技风 + 品牌暖橙 `#E2621B`；全部截图取自真实运行的 Knot 0.2.5。

## 1. 交付文件

| 文件 | 说明 |
|---|---|
| `final.mp4` | **成片**：1920×1080、30fps、90.0s、H.264 High + AAC 48kHz 立体声，faststart |
| `cover.jpg` | B 站 16:9 封面（1920×1080，由 `src/make_cover.py` 生成） |
| `subtitles.srt` | 30 条字幕，UTF-8，时间码与旁白/烧录字幕一致 |
| `storyboard.md` | 分镜脚本（时间码、旁白、画面、素材、音效、验收对照） |
| `narration.md` | 旁白定稿、字数统计、TTS 参数、分段实测时间码、高亮词表 |
| `assets_used.md` | 素材目录扫描结果、缺项清单、截图来源与脱敏说明、自绘动效与音频来源 |
| `README.md` | 本文件：规格、验收入口、工程结构、重渲染方法 |
| `assets/` | 真实截图（8 张，统一 1500×950）、品牌 logo、TTS 分句 mp3 |
| `audio/` | 旁白 mp3、程序合成 BGM/SFX、混音中间文件 `mix_final.wav` |
| `src/` | 可编辑工程：分镜动效渲染器、字幕、混音、音频合成、TTS、构建脚本 |
| `build/` | 渲染中间产物（分块 mp4、预览帧、日志）；不属于交付必需，可删除后重建 |

> 所有素材、脚本与成片均在本目录内；原始仓库代码与已删除的 `client/src-tauri/gen/android/...` 工作区改动未做任何修改。
>
> Git 同步时由 `video/.gitignore` 忽略 `build/`、`__pycache__/` 以及可再生的 `audio/bgm.wav`、`audio/mix_raw.wav`、`audio/mix_final.wav`；运行 `bash src/build_all.sh` 会重新生成这些音频并渲染成片。

## 2. 成片规格与验收

| 项 | 实测值 |
|---|---|
| 容器 / 编码 | MP4 / H.264 (High) + AAC LC |
| 分辨率 / 帧率 | 1920×1080 / 30 fps |
| 时长 | 90.000 s |
| 旁白 | Edge TTS `zh-CN-YunxiNeural`；汉字 293 字，第一人称短句 |
| 响度 | -16.3 LUFS，True Peak -1.3 dBFS，LRA 5.4 LU（旁白优先；静态增益 +8.2 dB 与限幅） |
| 自研标识 | 右上角「自研项目」0.2–89.5s 常驻；70.25–73.5s 全屏自研声明；84.5–89.95s 旁白/字幕/画面均为「本项目为团队自研」 |
| 关键点击 | 4 处完整模拟点击（生成身份串 11.05s、搜索框 18.95s、切换待办 28.95s、勾选待办 31.00s）：光标放大、虚线路径箭头、点击波纹、按钮/控件外发光 |
| 重点强调 | ≥6 处「背景暗化 + 局部放大 + 橙色描边 + 标注线 + 短字幕」：生成身份串、本地搜索、标签筛选、勾选待办、截止时间、待办分组、加密边界、冲突处理、收纳分组等 |
| 爆炸式强调 | **恰好 3 处**：0.30s（片头 logo）、46.00s（加密盾牌）、70.50s（自研声明 logo）；约 0.62–0.68s 衰减，含 70–92 个粒子 + glow + 低频 boom |
| 转场 | 9 处，同一「暖橙光带 + 轻推拉 + 0.34s 交叉淡化」模板；片头 logo 光晕入场，片尾 1.05s 淡出 |
| 音频 | 旁白主轨；BGM 轻科技感程序合成（约低于旁白 10dB+）；点击/转场/强调/boom 分类音效；全部可商用/可再生成 |

> 实测命令与结果（渲染后执行）：见本文件末尾「渲染验证记录」。

## 3. 工程结构

```
video/
├── final.mp4
├── subtitles.srt
├── storyboard.md / narration.md / assets_used.md / README.md
├── assets/
│   ├── logo.png                      # 来自 client/src-tauri/icons/icon.png
│   └── screenshots/                  # 00_setup … 07_my_todos（1500×950 真实界面）
├── audio/
│   ├── s01_hook.mp3 … s10_cta.mp3    # 旁白分段
│   ├── bgm.wav, sfx_click.wav, sfx_whoosh.wav, sfx_ping.wav, sfx_boom.wav
│   ├── mix_raw.wav, mix_final.wav    # 混音中间产物 / 最终音轨
└── src/
    ├── render_video.py               # ★ 主动画/动效/镜头/截图映射/字幕烧录/转场
    ├── subtitles.py                  # 30 条字幕 + SRT 导出
    ├── narration_segments.json       # 旁白文案 + 起始时间（配音源）
    ├── narration_timed.json          # 实际 TTS 时长（生成）
    ├── make_cover.py                 # 生成 B 站 16:9 封面 cover.jpg
    ├── gen_tts.py                    # Edge TTS 合成（需网络，可跳过用现有 mp3）
    ├── gen_audio.py                  # 纯 Python 合成 BGM + 4 类 SFX（48kHz）
    ├── mix_audio.py                  # 旁白 + BGM + SFX 混音，生成 90.0s mix_raw.wav
    ├── render_parallel.sh            # 3 进程分块渲染 → 拼接 → 字幕 → 封装
    └── build_all.sh                  # 一键全流程
```

## 4. 如何修改与重渲染

环境：`ffmpeg 5.1+`、`ffprobe`、`~/.venvs/video/bin/python`（Python 3.11 + Pillow 13；无需 numpy）、Noto Sans CJK SC 字体、DejaVu Sans Mono。`EDGE_TTS` 仅在需要重新合成旁白时用到。

```bash
cd video

# 0) 只改某一帧看效果（不重编码）
~/.venvs/video/bin/python src/render_video.py --preview 11.2,31.4,50.8,71.0,86.0

# 1) 一键全量重渲染（旁白 mp3 已存在时不联网）
bash src/build_all.sh

# 2) 只改字幕/高亮词：编辑 src/subtitles.py 或 render_video.py 的 KEYWORDS 后
bash src/render_parallel.sh

# 3) 只改音频：编辑 src/narration_segments.json / src/mix_audio.py / gen_audio.py 后
~/.venvs/video/bin/python src/gen_tts.py --force        # 可选，需网络
~/.venvs/video/bin/python src/mix_audio.py
ffmpeg -y -i audio/mix_raw.wav -af "volume=8.2dB,alimiter=limit=0.84:attack=5:release=80:level=false" -ar 48000 -ac 2 audio/mix_final.wav
bash src/render_parallel.sh
```

**常改位置速查（均在 `src/render_video.py`）**
- 色板 / 字号：顶部 `INK / ORANGE / PANEL / ...` 与 `F(size, weight)`；
- 屏幕布局：`CX, CY, CW, CH = 760, 172, 1020, 646`（浏览器框内容区位置）；
- 截图镜头：`cam_point / cam_rect / cam_mix`，镜头参数形如 `(画面中心源 x, 中心源 y, 缩放)`；
- 模拟点击：`draw_click_motion(base, t, t_start, t_click, start, target, ...)`；目标点由 `cam_point(cam, 截图像素x, 截图像素y)` 得到；
- 局部强调：`draw_cam_and_focus(...)`（暗化 + 描边 + 标注线 + 短字幕）；
- 爆炸点：`draw_burst(base, t, t0, center, seed=..., n=..., rmax=...)`，全片仅 3 次（0.30 / 46.00 / 70.50）；
- 场景分段：`scene_hook / scene_position / scene_s1 / scene_s2 / scene_s3 / scene_encrypt / scene_sync / scene_todos / scene_selfdev / scene_cta`；
- 全局转场：`TRANSITIONS`（9 处，同一 `light_transition`）；
- 常驻角标与字幕：`add_global_overlays`。

**替换真实截图**：把 1500×950 同名 PNG 覆盖 `assets/screenshots/` 对应文件即可；如分辨率不同，会按 1500×950 的源坐标系重新裁切，建议保持 1500×950，或同步更新 `cam_bounds` 内的 `1500.0 / 950.0` 与 `CW/CH`。

**重新配音**：修改 `src/narration_segments.json` 的 `text` 与 `start`（秒），运行 `gen_tts.py --force` 得到实际时长；再同步 `src/subtitles.py` 的 `CUES` 时间与 `src/mix_audio.py` 的 SFX 时间列表。注意 `s09`、`s10` 的语速为 `+14%`，其余 `+8%`。

**更换联系方式/仓库链接**：修改 `scene_cta()` 中 `"联系团队：待补充"` 为真实信息，并可在 `phase_g_b/phase_g_c` 内加二维码图（当前按缺项清单不编造链接）。

## 5. 素材与合规说明（摘要，详见 `assets_used.md`）

- 原始「截图/录屏素材目录、logo 路径、品牌色、目标受众」未在需求中填写：已扫描仓库，缺项全部列在 `assets_used.md`；没有编造任何素材。
- 截图来自真实 `Knot_0.2.5_amd64.deb` 客户端 + 仓库自带 `Knot.Api` 本地 SQLite 服务 + 全新演示身份/演示组织/演示笔记，窗口 1500×950 实拍；不含真实账号、真实服务器、密码、密钥、二维码、真实笔记或客户信息。
- `05_todo_before_check.png` → `06_todo_editor.png` 是真实点击同一复选框前后的状态；视频中仅在后期叠加统一的模拟光标、路径箭头、波纹、外发光与标注，不伪造界面状态。
- 全片无「最 / 第一 / 100% / 完全原创 / 彻底安全」等表述，无客户、下载量、营收等虚构数据；CTA 的联系方式按要求标注「待补充」。

## 6. 渲染验证记录

以下为 2026-12-18 对最终 `final.mp4` 的实测结果（ffmpeg/ffprobe 5.1.9）：

```text
容器/视频/音频 : MP4 / h264 (High) yuv420p 1920x1080 30fps / aac (LC) 48000Hz stereo
时长/帧数      : 90.000000 s / 2700 帧
文件大小       : 15,064,397 bytes（约 14.4 MiB）；总码率 1,339,057 bps
视频码率       : 1,133,075 bps；音频码率 197,137 bps
AAC 音轨响度   : I = -16.3 LUFS，LRA = 5.4 LU，True Peak = -1.3 dBFS
黑场检测       : 仅片尾淡出 89.6333–89.9667 s（0.333 s）；片头无黑场
SRT            : 30 条；首条 00:00:00,550 → 00:00:02,050；末条 00:01:26,350 → 00:01:29,950
SHA-256        : final.mp4 = 6e81bcf471cd60589923296270c5f165bd3962b470405ee2daaa7abfeb7940c3
                 subtitles.srt = 4e7049c06275ff5c8155ef1f10d4e92474aa5221ce56b0eb5ab9f2f464a1930a
```

**抽帧复核**：`build/contact_sheet.png`（每 2.5 秒一格，5×7 共 35 格）与 `build/final_frames/`（14 张关键帧 jpg）均从最终 `final.mp4` 直接解码抽取，已人工检查：
- 0.35s 片头 logo 光晕 + 0.3s 粒子爆散 + 右上角「自研项目」角标；片尾 88.85s 起淡出；
- 11.1s 光标落点位于「生成身份串」按钮中心，点击波纹与外发光可见；12.3s 推近强调框完整包住按钮；
- 31.4s 勾选后行出现删除线、顶部显示「剩余 3/4」且聚焦框未遮挡文字；
- 36.5s / 64.0s / 68.5s 的「到点提醒」「我的待办」场景沿用勾选后的 3 项状态（已逾期 1 / 以后 1 / 无日期 1），前后连续；
- 46.00s 加密盾牌与 70.50s 自研声明 logo 处各有一次短促粒子爆散；全片无持续闪烁或遮挡正文的爆炸；
- 75.5s 架构卡、77.8s 平台卡、86.0s CTA 中「本项目为团队自研」与「联系团队：待补充」清晰可读；
- 烧录字幕关键词橙色高亮正常，底部不遮挡画面主体；音频与画面关键事件时间码一致。

**可复现性**：`bash src/build_all.sh` 可重建全部产物；贴图替换后可用 `--start/--end` 只重渲染受影响的 30 秒分块（如本次仅重渲染 `part_1` 与 `part_2` 后重新拼接、封装）。


## 7. B 站发布记录

- **状态**：已发布并开放浏览（2026-12-18 14:42:46 投稿，约 1 分钟后转码完成）
- **稿件**：`BV1QiUazmEUL`（aid `117805936546278`）
- **链接**：https://www.bilibili.com/video/BV1QiUazmEUL
- **标题**：【自研项目】待办记在电脑上，出门就忘了？我们做了加密记事待办 Knot 结记
- **分区**：科技 · 计算机技术（tid=171）
- **可见范围**：开放浏览；自制（copyright=1）；允许转载（no-reprint=0）
- **封面**：`cover.jpg`（已上传，B 站封面地址 `https://archive.biliimg.com/bfs/archive/7c846e92cf54bc9731ed62beab9cc0085337f898.jpg`）
- **标签**：自研项目, 效率工具, 记事本, 待办清单, 隐私保护, 加密, 跨平台, 独立开发
- **上传日志**：`build/biliup_upload.log`；稿件详情快照：`build/biliup_show.json`
- **说明**：简介里已注明「本项目为团队自研；演示数据为独立创建的演示内容；安装包、文档与联系方式待补充」，未放任何真实联系方式或外链。
