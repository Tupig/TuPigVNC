# 缝迁移七步总结（C++↔C# ABI → 托管化收口）

> 2026-12-28 完成。目标：把 TigerVNC 上游 3.4 万行协议栈（不动）与
> 托管 UI 之间那条 C ABI 缝，从「C++ 拥有事件循环 + 跨线程委托回调」
> 收口为「C# 拥有事件循环 + 单轮泵原语」，消灭野指针类回调 bug 的土壤。

## 七步对照表

| 步 | 内容 | 提交 | 发版 | 真机验收 |
|---|---|---|---|---|
| 1 | ABI 行车记录仪（逐入口计数 + 回调统计） | 3c8f8bbcc | v1.1.121 | 基线录入 |
| 2 | 事件分发下沉托管泵（VncEventPump） | ca4e84ae7 | v1.1.122 | ✅ 2 小时 callbackFired=11695 threw=0 dropped=0 |
| 3 | 事件循环驱动权移交（pumpOnce 单轮原语） | d3fb368d9 | v1.1.124 | ✅ vnc_start_loop=0、vnc_pump_once=16433 持续增长 |
| 4·一 | 托管驱动线程登记 loopThreadId_（堵 UAF） | cd9f5e861 | v1.1.126 | 随二批 |
| 4·二 | 双路径文档化 + 同步回调语义固化 | db431e420 | v1.1.126 | — |
| 5 | 帧缓冲契约定稿（VncAbi.h 六节） | 93ee27778 | v1.1.127 | 属性测试 3 项 + 变异真红 |
| 6 | ABI 瘦身（删 6 测试桩，导出面 70→64） | 359dd7acc | v1.1.128 | 构建/冒烟/字符串核对 |

## 关键决策与不变量

- **ABI 行车记录仪**：`vnc_get_abi_snapshot` 输出逐入口调用计数，
  是两条驱动路径的判别器（vnc_start_loop=0 即 C++ 内部线程不再被用）。
- **VncEventPump**：ConcurrentQueue + 专职泵线程 FIFO；MaxQueueDepth=4096；
  不变量 dispatched+dropped=total。
- **VncLoopDriver**：C# 专职线程逐轮 `vnc_pump_once(100ms)`；状态机单向
  Created→Running→Stopped；Stop 任何线程可达。
- **loopThreadId_ 登记**（第 4 步修的真实 UAF）：pumpOnce 入口幂等登记线程 id，
  否则托管路径下 isOnEventLoopThread() 恒 false，「回调线程销毁」走错分支
  直接 delete 正在运行的对象。
- **帧缓冲契约**（VncAbi.h 定稿）：C# 分配拥有、C++ 只写不存；stride ≥ width*4
  且非负；错误码 0/1/-1；写边界 = 64 位坐标 + 矩形裁剪 + 行末字节校验；
  空帧语义只测「绝不伪成功」。
- **兼容承诺**：vnc_start_loop 已发版有承诺故保留在 ABI；C# 死导入已删
  （第 7 步评估：C# 程序集不对外承诺 ABI，产品无调用者）。

## 第 7 步清账记录

- vnc_start_loop 退役评估：C++ 侧保留（兼容承诺）；C# 死导入删除。
- ABI 快照（`abiNames_` 运行时注册）：test 桩名字随第 6 步删除自然消失，
  历史基线日志里的 vnc_test_* 条目为旧版本产物，对照新版时忽略即可。
- 坑账：K-195（正则批量删声明删残）已录 handoff-keng.md。
