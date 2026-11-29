# CTS AutoScript v1.3.6 发布说明

发布日期：2026-11-29

只修一个 bug，但它是「界面看着像坏了」的那一类。

---

## 修复：现实升级购买模式点了没反应

**现象**：点「推荐优先 / 只按推荐 / 价格优先」任意一个，会弹出提示（说明点击有效），
但按钮的选中高亮**不动**，始终停在「推荐优先」。

**根因**：宿主在「把插件状态转给界面」这一层用白名单逐字段拷贝，
而「自动重启」那一段（拷贝了 13 个字段）**漏了 `realityBuyMode`**。

完整链路是这样的：

```
界面点击 → 发命令 setRealityBuyMode → 插件保存成功（日志里能看到）
                                    ↓
插件回传 status.realityBuyMode = priority   ← 值是对的
                                    ↓
宿主 AgentStatusMapper.ToFrontendJson 逐字段拷贝   ← 这里漏了，字段被丢弃
                                    ↓
界面收到 status 里没有 realityBuyMode → 回落成 "auto"
                                    ↓
宿主每 1 秒刷一次状态 → 把刚点的按钮改回「推荐优先」
```

因为刷新是每秒一次，界面上看到的就是「闪一下又弹回去」，
实际表现成「点了完全没反应」。

**修复**：在 `AgentStatusMapper.ToFrontendJson` 的自动重启段补上这个字段。

---

## 顺带修复两个同类的漏传字段

排查时用脚本把「界面读的字段」与「宿主转发的字段」做了全量比对，又发现两个：

| 字段 | 漏传的后果 |
|---|---|
| `realityFallbackToCost` | 「推荐项买不起，已按价格兜底」这句提示永远不显示 |
| `tapTargetsSelected` | 「点击货币清单」的选中态永远显示全选 |

现在比对结果为空：界面引用的字段，宿主全部转发。

---

## 验证

用 CDP 连到宿主界面做真机验证：

**修复前**（点击「只按推荐」，每 200ms 采样）：

```
点击前:   auto* | priority | cost
点击后:   auto  | priority*| cost     ← 正确
+200ms:   auto* | priority | cost     ← 被改回去了
+400ms ~ +4000ms: 一直是 auto*
```

**修复后**：

```
点击后:   auto | priority*| cost
+200ms ~ +4000ms: 一直是 priority*    ← 稳定保持
```

**连续切换 5 次**（cost → auto → priority → cost → priority），每次间隔 1.4 秒
（超过一个刷新周期），每次点击后 1.4 秒仍保持正确：

```
clicked cost     → active cost
clicked auto     → active auto
clicked priority → active priority
clicked cost     → active cost
clicked priority → active priority  ← 最终保持
```

插件日志同时记录到全部 6 次模式变更，前后端完全对应。

---

## 这个 bug 为什么一直没被发现

它只在「宿主透传层」出问题，而：

- 插件日志正常（命令到达、保存成功）
- 界面点击正常（有 toast 提示）
- 界面刷新正常（其它字段都在动）

三层各自看都没问题，只有把「点击后的状态变化」按时间采样才能看到被覆盖。

排查用的方法：CDP 注入 `MutationObserver`，记录每次 class 变更的时间与快照，
发现「点击后 63ms 就被改回」，再顺着「谁在每 1 秒改它」追到宿主的 status 刷新，
最后比对「界面读什么」和「宿主给什么」才定位到漏传。
