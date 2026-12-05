# LolikLLM Studio — итоговый отчёт сессии (2026-12-06)

## 1. Что выпущено

**Версия 1.0.1 «Performance & Stability»**, установлена поверх 1.0.0 без переустановки.
Пользовательские данные не тронуты: `%LOCALAPPDATA%\LolikLLM` (настройки, чаты, память
проектов, SQLite, API-ключ, логи, слоты), папка `models\`, конфигурация OpenCode.

Состав:

| Компонент | Изменение |
|---|---|
| Движок (форк llama.cpp `db7654fe`) | Turing MMQ для k-квантов при `ne11 >= 2`, fused gate/up+GLU, откат Q6_K AVX2 repack |
| Backend (.NET 10) | планировщик VRAM, draft-state, карантин повреждённых JSON, границы таймаутов |
| Studio (WPF) | стабильность переключения режимов, виртуализация чата, локализация 500/500 |
| Context Engine | Smart/Auto Compact, undo, точный учёт токенов, overflow guard, память проекта |
| Документация | README/README_RU, REPORT, RELEASE_1.0.1, TURBO_MEASURED, THIRD_PARTY_NOTICES |

## 2. Измеренные результаты (эта машина)

Оборудование: Ryzen 5 5500 (6C/12T), RTX 2060 SUPER 8 GB (Turing SM 7.5, PCIe 3.0 x16),
32 GB DDR4-3200 dual channel, Windows 11 Pro 26200, драйвер 591.86 / CUDA 13.1. Разгона нет.

| Режим | Контекст | Decode | Prefill | VRAM |
|---|---:|---:|---:|---:|
| Turbo Balanced 32K + DFlash n-max 3 | 32K | **79,68 t/s** пик; 70,4–72,3 t/s release-check | 383 t/s | 7 692 / 315 МиБ |
| Turbo Long 64K, без draft | 64K | 48,5–49,4 t/s | 409–419 t/s | 7,2–7,4 ГБ |
| Smart 35B-A3B | 64K | **22,8 t/s** release-check; 23,05 ± 0,85 `llama-bench` | 40–65 t/s | 6 909 / 1 098 МиБ |

Smart зависит от свободной RAM (21,9 ГБ экспертов читаются из памяти каждый токен).
Исторические 33,2 t/s получены на этой же машине при простое; в публичном README они указаны
как отдельная строка, а не как текущий результат.

Проверки: 2875/2875 `MUL_MAT`, 10/10 Context Engine, greedy-эквивалентность 1.0.0 ↔ 1.0.1,
release-check через реальный control API для всех трёх режимов, `/api/health` = 1.0.1,
`opencode models` показывает модели Lolik.

## 3. Найденные и исправленные проблемы этой сессии

1. **Регрессия 35B от Q6_K AVX2 GEMV.** Новый x86 repack дал 18,91 ± 0,31 t/s против
   23,05 ± 0,85 у штатного vecdot на том же движке. Патч откачен, движок пересобран.
2. **Падение Smart 64K при недостатке VRAM.** `cudaErrorSharedObjectInitFailed` в
   `ggml_cuda_mul_mat_q` при ~7,0 ГБ свободных: оценка планировщика не включала CUDA-контекст.
   Добавлен `CudaRuntimeReserveMb = 350`; при нехватке предлагается 48K/32K, а не падение.
3. **Планировщик при переключении режимов** учитывает память, которую освободит старый движок.
4. **Draft-state** больше не протекает между профилями; fallback виден в UI.
5. Context Engine и UI — список из 15+ исправлений в `docs/REPORT.md`.

## 4. Исследование 1.1.0

Сохранено локально (не публикуется):

- `docs/NEXT_GENERATION_RESEARCH.md` — полный разбор с метками MEASURED / ESTIMATED / HYPOTHESIS.
- `docs/NEXT_GENERATION_ROADMAP.md` — приоритеты, бюджет, критерии приёмки.
- `docs/research/gdn-turing.md` — GDN chunk-4 fp32 SIMT scan: EST 88–95 t/s.
- `docs/research/dflash-verify.md` — устранение replay через K-slot снимки: 18–22 % шага.
- `docs/research/turing-matmul.md` — few-row MMQ, Q6_K MMVQ ≤ 8 строк.
- `docs/research/smart-35b-cpu.md` — MoE bandwidth-bound; единственный путь к 45–55 t/s — pipeline.
- `docs/research/state-of-the-art.md` — FLA, ExLlamaV3, актуальные PR llama.cpp.

Порядок работ 1.1.0: P0 GDN-ядро (наибольший ожидаемый выигрыш), P1 `--backend-sampling`,
P2 снимки K-слота, P3 Q6_K MMVQ, P4 few-row MMQ, P5 Smart `-ub 768`.

## 5. Ограничения и риски

- 32K — практический максимум Turbo с DFlash на 8 ГБ; 64K — без draft.
- Smart требует 32 ГБ RAM и чувствителен к фоновой нагрузке.
- Turing не имеет FP8/MMA; оценки ускорения GDN — гипотезы, пока не измерены.
- Публикуемая сборка содержит только проверенные изменения; FA vec-путь и Q6_K repack в неё
  не входят.

## 6. Артефакты

- Установленная версия: `dist\LolikLLM-1.0.0` (обновлена на 1.0.1 на месте).
- Портативная сборка: `dist\LolikLLM-1.0.1`.
- Патчи движка: `patches/lolik-engine-1.0.1.patch`.
- Резервная копия движка: `backup\engine-1.0.1\`.
- GitHub: `https://github.com/Lolik227-spec/LolikLLM-Studio`, тег `v1.0.1`.
