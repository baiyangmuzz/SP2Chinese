# SimplePlanes 2 繁體中文漢化

**English:** Traditional Chinese localization for [SimplePlanes 2](https://store.steampowered.com/app/2840470/), based on the excellent Simplified Chinese project [SP2Chinese](https://github.com/baiyangmuzz/SP2Chinese) by baiyangmuzz. Runtime text replacement via BepInEx/Harmony, dynamic CJK font atlas that fixes tofu boxes in chat and UI, English/Chinese toggle hotkey, and more. The game has no i18n framework; all strings are replaced at runtime.

本專案是 [SP2Chinese](https://github.com/baiyangmuzz/SP2Chinese)（簡體中文漢化）的**繁體中文**分支，目標是為 SimplePlanes 2 提供完整的繁體中文介面。

**目前狀態：** 仍在轉換與校對中。詞庫尚未完成簡轉繁與人工校對，安裝器與更新機制也尚未針對本倉庫調整。歡迎一起貢獻！

---

## 專案資訊

| 項目 | 內容 |
|---|---|
| 詞庫條目 | 約 10,496 條（繼承自 SP2Chinese） |
| 原作者（簡體版） | 白楊木（[baiyangmuzz](https://github.com/baiyangmuzz)） |
| 本倉庫 | https://github.com/7884857/SP2-TraditionalChinese |
| 上游簡體專案 | https://github.com/baiyangmuzz/SP2Chinese |
| 遊戲 | [SimplePlanes 2](https://store.steampowered.com/app/2840470/)（Early Access） |

遊戲官方目前只提供英語介面，且沒有內建多語言框架。因此採用 BepInEx + Harmony 在執行時替換文字。

---

## 目前進度

- [x] Fork 上游簡體專案
- [x] 更新 README 為繁體中文說明
- [ ] 詞庫簡轉繁 + 人工校對
- [ ] 調整外掛名稱、設定檔、安裝器文字為繁體
- [ ] 更新 manifest / 更新來源指向本倉庫
- [ ] 測試與發布第一個可用版本

---

## 安裝（目前暫不適用）

> **注意：** 本倉庫目前尚未提供獨立的繁體中文安裝包。  
> 若你現在就想玩中文版，請先使用上游簡體漢化：  
> [SP2Chinese Releases](https://github.com/baiyangmuzz/SP2Chinese/releases/latest)

未來繁體版本完成後，安裝方式預計會與上游類似（一鍵安裝器或壓縮包）。

---

## 翻譯範圍（繼承上游策略）

以下內容刻意保留英文原文：

- 官方載具名稱（Adder、Dragon、Kicking Fish 等）
- 挑戰與賽道名稱（The Big L、On Rails、Driftwood Air Race 等）
- 品牌名稱（Jundroo、SP Logo 等）
- XML 編輯器中顯示的屬性名稱與列舉值（partType、Part、Slice 等）
- 載具說明中的載具名稱與作者名稱

完整清單見 [`dict/do-not-translate.txt`](dict/do-not-translate.txt)。

---

## 如何貢獻

1. **詞庫轉換與校對**（最優先）  
   詞庫格式為 `英文<TAB>中文`，主要檔案在 `dictionary_zh_cn.tsv` 與 `dict/` 資料夾。

2. **回報問題**  
   歡迎開 Issue 回報翻譯問題、漏譯或建議。

3. **Pull Request**  
   歡迎直接送 PR。建議先從詞庫批次檔開始。

上游貢獻說明可參考：[CONTRIBUTING.md](CONTRIBUTING.md)（目前仍為簡體版內容）。

---

## 目錄結構（與上游相同）