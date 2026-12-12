# MerchantBlacklist / 商店黑名单

本地普通商店的遗物、药水、卡牌黑名单。当前源码版本 **0.3.2**。

2026-12-13 的 0.3.2 适配游戏 **0.115.0**。联机时，购买已经替换过的库存会先撤回自己的路线票。选奖励时不能重投，交易结束后可以重新投票。如果队伍已经移动，购买会取消。等待撤票时断线或离开原库存同样会取消，迟到的确认不会补发商品。

2026-11-14：0.3.1 自动版本分发包已更新至既有公开工坊条目 `3747498557`；中英文说明、线上包体大小和公开状态已回读核对。验证范围与已知限制见 `docs/VALIDATION.md`。

支持游戏 **0.107.1、0.111.0、0.113.0、0.114.0、0.115.0**。统一包体内的版本启动器自动选择对应目录，无需玩家手动换包；三个目录复用同一份反射兼容实现。无硬依赖，RitsuLib / ModConfig 为可选集成；`affects_gameplay = false`。

## 功能

- 进入自己的普通商店后，把命中黑名单的商品替换为可用候选；没有可用候选时保留原商品。
- 遗物只从已解锁的本角色、共享及合适的扩展池选择，保持原槽位稀有度，排除已持有及同店重复遗物；不额外消耗遗物抓袋。
- 全局黑名单与角色黑名单叠加，包含愚人角色分类。
- 默认 `F10` 或暂停菜单的「商店黑名单」打开设置；面板跟随客户端语言显示中文或英文。
- 商店内默认 `Shift + 右键` 拉黑商品并立即重新过滤，修饰键可在可选设置集成中调整。
- 卡牌保留原生类型、稀有度、升级与促销规则。新版购买后的补货会再次过滤，售罄槽位不会被黑名单功能重新填满。
- 只处理本地玩家的库存，不过滤队友库存，也不修改战斗、宝箱、事件或卡牌奖励。Blitz 六选三服务不在过滤范围。

## 联机及历史记录

0.113.0 至 0.115.0 支持主机或客机单端安装。库存替换使用独立随机状态，不推进原生玩家随机流。对本地已经替换过的普通商品，本地继续执行原生购买，网络改为发送实际商品和费用；没有发生替换的商店、单机和删卡继续使用原生购买入口。

**未安装端的历史可能留下异常痕迹**：原始商品仍显示未购买，替换后购入的商品另记为获得，支出显示为金币损失。仅安装端的正常购买记录不能代表双方历史相同。此版本接受并保留这项限制。

购买后触发的完整玩家字段依赖正常过图同步收敛。商店内尚未同步时，未安装端的存钱罐已购物标记等字段可能暂时不同。客机单端安装时，商店内断线重连实测会使该标记从主机的旧状态恢复；物品与金币一致不代表完整字段无损。过图后的底层重连数据恢复已通过后台检查，不等同于正常菜单续档或重连后完整游玩验收。

购买期间拒绝重抽；过图同步和战斗期间拒绝新版适配操作。发送发生异常时停止本库存的后续适配购买和重抽，避免重复发货或扣费，不承诺已经回滚双方状态。

与 **RefreshShop 0.3.6** 合用时：首次刷新之前由黑名单处理替换商品购买，RefreshShop 刷新之后由其购买桥接接管，避免发送两份结果。两者不互为必需前置。

## 安装及配置

把发布包中的整个 `MerchantBlacklist/` 文件夹放入游戏的 `mods/`，启用后重启游戏。必须保留 `bin/`，不能只复制根目录 DLL。不要同时保留多份同 ID 包体。

```text
mods/MerchantBlacklist/
  MerchantBlacklist.dll              # 自动分发启动器
  mod_manifest.json                  # 统一版本 0.3.2，最低游戏版本 0.107.1
  bin/g0.107.1/MerchantBlacklist.Impl.dll
  bin/g0.111.0/MerchantBlacklist.Impl.dll
  bin/g0.113.0/MerchantBlacklist.Impl.dll
```

0.114.0 和 0.115.0 复用 `g0.113.0` 中的实现，运行时检测撤票接口。启动器优先精确匹配游戏版本；没有精确目录时选择不高于游戏版本的最高目录，低于最低支持版本时拒绝加载。版本无法识别时沿用共享启动器的最新目录回退策略，不代表尚未测试的新游戏版本已经兼容。

配置默认位于 `%APPDATA%/SlayTheSpire2/mods_settings/MerchantBlacklist.json`；设置了游戏的 `SLAY_THE_SPIRE2_APPDATA` 隔离目录时，黑名单配置跟随该目录。旧配置格式继续迁移，全局和已有角色数据保留。

`RAPID_SHOT` 和 `TWIN_SHOT` 在对应游戏中会自动按实际卡名归一、去重，也接受以 `CARD.` 开头的完整写法。0.113.0 使用旧 ID，0.114.0 与 0.115.0 使用新 ID。两张牌都不存在的旧版会保留原值。读取时不会改写文件，下次编辑保存时写入当前版本使用的 ID。

## 构建及验证

```powershell
# 默认只构建 .publish/package/MerchantBlacklist
.\build.ps1 -Configuration Release

# 准备待发布目录 torelease/MerchantBlacklist，备份旧平铺 staging
.\build.ps1 -Stage

# 明确需要部署到本机游戏时
.\build.ps1 -Configuration Release -Deploy

# 分发选择与损坏/缺失包体诊断
.\test-package.ps1

# 六个 SDK 构建（五个版本）的真实启动器、初始化、过滤和面板回归
.\test-loader.ps1

# 临时安装目录：升级失败回滚、平铺迁移、新装和配置保留
.\test-deploy.ps1

# 当前安装游戏的原生过滤及购买边界回归
.\test.ps1

# 旧 SDK 原生过滤回归，复用当前资源包
.\test.ps1 -LegacyApi -GameDataDir 'D:\A-Developing\tools\sts2_sdk_by_version\v0.111.0+build24724944'
.\test.ps1 -LegacyApi -GameDataDir 'D:\A-Developing\tools\sts2_sdk_by_version\v0.107.1'

# 0.115.0 撤票、选牌、重投和移动中拒绝购买，可直接指定已构建的版本包
.\test-network.ps1 -VoteProtection -PackageDir .\torelease\MerchantBlacklist
.\test-network.ps1 -VoteProtection -CombinedRefresh
.\test-network.ps1 -VoteProtection -BothInstalled -CombinedRefresh -ReverseLoadOrder

# 原生 ENet 双进程，分别覆盖主机单装与客机单装
.\test-network.ps1 -Courier -Effects -CombatRound -Fool
.\test-network.ps1 -CombinedRefresh -Courier -Effects -CombatRound -Fool
.\test-network.ps1 -CombinedRefresh -ReverseLoadOrder -Courier -Effects -CombatRound -Fool

# 隔离磁盘保存/加载、原生续档初始化、再次购买、战斗和重连数据检查
.\test-network.ps1 -DiskResume -Rejoin -Courier -Effects -CombatRound -Fool
.\test-network.ps1 -BothInstalled -DiskResume -Rejoin -Courier -Effects -CombatRound -Fool
# 上述两条也可叠加 -CombinedRefresh，以及 -ReverseLoadOrder

# 商店内重连仅为诊断：必须检查 completeOwnerStatePreserved，不能只看 pass
.\test-network.ps1 -Fool -RejoinInShop
```

测试使用隔离数据，不覆盖正式存档。`test-loader.ps1` 从实际包体入口加载实现，等待自然延迟初始化，并检查 Godot 回调与面板；`test-network.ps1` 的已安装端同样通过包内启动器加载。旧 SDK 测试复用当前资源包，不代表旧版完整画面验收。磁盘恢复回归覆盖重新初始化后进入新商店并继续购买和战斗，不包含菜单加载大厅交互或恢复原商店的逐槽库存。验证范围及限制见 `docs/VALIDATION.md`。`.publish/`、`torelease/` 和 `release/` 仅作本地构建快照及归档，不提交。

## English

Blacklist relics, potions and cards in your own normal merchant inventory. Supports game 0.107.1, 0.111.0, 0.113.0, 0.114.0 and 0.115.0 with one package and an automatic version loader. Install the entire MerchantBlacklist folder, including bin. All three version directories currently share the same reflection-based implementation. Press F10, use the pause menu, or Shift + right-click a shop item. RitsuLib and ModConfig are optional.

On 0.115.0, a filtered purchase waits for the map vote withdrawal, keeps voting paused throughout reward selection and rejects purchases while moving. A disconnect or shop change during withdrawal cancels the transaction. Existing Rapid Shot and Twin Shot settings follow the installed game in both directions.

Host-only and client-only installation are supported on 0.113.0 through 0.115.0 by retaining native local purchases and transmitting concrete items and gold through native messages. Replacement generation preserves vanilla RNG state and does not consume the relic grab bag. Remote inventories are never filtered. Sold slots remain empty; unavailable replacements keep the original item. Blitz services and non-merchant rewards are excluded.

**History on an unmodded peer can reveal differences:** original stock may appear unpurchased, acquired replacements appear as additional obtained items, and spending appears as gold lost. Purchase-hook fields converge through the normal room-transition player synchronization, rather than immediately in the merchant. In-shop reconnection with client-only installation can restore stale purchase-hook fields from the host, including Maw Bank's purchase flag. These are known limitations.

Compatible with RefreshShop 0.3.6 before and after its first refresh, without duplicate purchase-result messages. Automated tests use the native game assemblies and two separate headless ENet peers; they do not establish remote Steam-session, normal-menu resume or full-run acceptance.

MIT License.
