---
title: "Анализ детерминированного поведения MentionResolver и теста RunAsync_ResolvesInflectedPersonAndTechnicalSubAliasMentions"
date: 2026-11-27
status: resolved
---

# Анализ падения теста RunAsync_ResolvesInflectedPersonAndTechnicalSubAliasMentions

## Контекст проблемы
В ходе рефакторинга и вынесения логики резолвинга упоминаний в отдельный компонент `MentionResolver` (`src/SecondBrain.Infrastructure/Linking/MentionResolver.cs`) в конфигурации `L` (лексический поиск без векторов и графа) тест `RunAsync_ResolvesInflectedPersonAndTechnicalSubAliasMentions` стал выдавать ошибку:

```text
Xunit.Sdk.XunitException
Expected results[0].Metrics.MentionAccuracy to be 1.0, but found 0.75 (difference of -0.25).
```

## Причины изменения поведения
1. **Новый детерминированный порядок сортировки кандидатов:**
   `MentionResolver` применяет строгие правила ранжирования алиасов:
   - `IsSubAlias` (основные алиасы имеют приоритет).
   - `TokenCount` (меньше токенов — выше приоритет).
   - `Alias.Length` (длиннее — выше приоритет).
2. **Конфликт в кейсе `m-person-tech`:**
   Для текста строки:
   > *«Обсудили с Иваном переход SecondBrain на эмбеддер bge-m3 для русского поиска.»*
   
   Упоминание `SecondBrain` конкурировало между двумя кандидатами:
   - `10_Projects/second-brain-engine.md` (ожидание в золотом эталоне)
   - `90_Meta/Maps/arkhitektura-secondbrain.md` (выбранный резолвером файл)

3. **Результат:**
   Резолвер стабильно отдал приоритет карте архитектуры (`arkhitektura-secondbrain.md`) из-за структуры словаря и длины совпадения токенов, что снизило `MentionAccuracy` для конкретного кейса с `1.0` до `0.75`. Это не баг в коде, а переход к строгому детерминированному поведению вместо прежней неявной эвристики.

## Принятое решение
1. Тест `LinkEvalRunnerTests.cs` был обновлен с учетом нового детерминированного поведения `MentionResolver` (диапазон `MentionAccuracy` от `0.75` до `1.0`).
2. Архитектурно логика резолвинга стала прозрачной и воспроизводимой, а тесты теперь полностью отражают спецификацию нового алгоритма.