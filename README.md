# TABCoopMod — 《亿万僵尸》(They Are Billions) 2~3 人 LAN / Steam 合作联机 Mod（LAN 分支）

> **本仓库是 [`Negative12/TABCoopMod`](https://github.com/Negative12/TABCoopMod) 的 LAN 分支**，已把上游 `v0.1.5 → v0.2.16` 的全部更新（独立基地多阵营模式、文档 14~21 的全部优化、`v0.2.12` 性能 HUD、`v0.2.13` 大厅换位与断线重连、`v0.2.14` 快照重载卡死修复、`v0.2.15` 基地传送失步与确定性加固、`v0.2.16` 多阵营经济与产权修复）移植进来，并在其上继续保留**原生局域网直连**（`CoopTransportMode.Lan`、IPv6 双栈、网卡分档排序、防火墙自动放行），详见 [`docs/21_LAN_MULTIPLAYER.md`](docs/21_LAN_MULTIPLAYER.md)。Steam P2P 与本地回环两条既有链路行为不变。发行版版本号 `v0.2.16-LAN`。

`TABCoopMod` 是为《亿万僵尸》（They Are Billions，Steam x64 v1.0.14.29）打造的无服务器合作联机 Mod。无需专用服务器，也**不会修改游戏本体 exe/dll 文件**，支持 **2~3 名玩家**通过局域网 TCP 或 Steam P2P 共同游玩生存模式、战役与自定义地图，并提供**执政官共控**与**独立基地（多阵营）**两种合作玩法。

## 联机特性

- **局域网 TCP 联机**：不依赖 Steam 大厅；房主监听端口（默认 `27099`），客机直接输入 `IP:端口` 或 `域名:端口`，支持 SakuraFRP / frp 等 TCP 内网穿透。
- **IPv6 双栈与异地直连**：本分支额外支持全局 IPv6 监听与 `[IPv6]:端口` 连接，双层 CGNAT 下仍可异地直连；无公网 IPv6 时自动改用 Radmin / Tailscale 等虚拟局域网。
- **房主房间码常显**：房主视图内直接显示可复制的房间码（`host:port`），客机一键粘贴加入；地址按物理网卡 / 虚拟网卡 / APIPA 分档排序，异地联机不再误给家内网地址。
- **连通性探测与防火墙放行**：加入前先做 TCP 探测并给出超时诊断；可选自动放行 Windows 防火墙入站规则。
- **执政官模式中途加入**：房主已在关卡内时，新客机仍可连接；加入时会全员短暂暂停并重新同步快照。独立基地模式暂不支持中途加入；房间满 3 人时会提示“房间已满”。
- **多地址自动优选**：域名解析到多个 IP 时并行尝试，自动选择握手最快的地址；链路信息会显示实际连接 IP。
- **记住上次地址**：成功加入/开房后保存上次 `IP/域名:端口` 与端口，下次可点【加入上次】直接重连。
- **手动同步**：局内顶部提供【手动同步 (F9)】按钮；房主触发重新导出快照，客机触发请求房主同步。
- **主机卡顿提示**：主机 tick 超过 500ms 未推进时，在底部状态栏显示正在等待哪个客机（落后 tick / 无上报）。
- **菜单同步暂停**：联机中按 ESC 或点击菜单按钮会先同步暂停，再打开游戏菜单，避免客机单方面冻结。
- **性能 HUD**：局内左上角显示 MSPT / TPS / 主机延迟，并提示算力 / 网络 / 队友慢瓶颈。
- **逐客机链路**：大厅显示每位客机到房主的链路类型与推算实际延迟。
- **本地快速路径**：本地回环 / 私网 LAN 且未开启网络波动模拟时，输入延迟固定为 1 tick；公网 frp / 公网 LAN 仍按真实 RTT 自适应。
- **亚格位置微修正通道**（本分支独有）：把 `[0.001, 0.5)` 格的亚像素漂移在积累成快照重建之前直接吸附回 Host 采样值，显著减少联机中的周期性卡顿重建。
- 当前版本已同步至上游 `v0.2.16`，包含性能 HUD、3P 大厅逐客机链路延迟、多阵营增强器/归属修复、基地传送失步修复、僵尸中点消除器、`DirectFastPath` SACK 修复等。
- `scripts/package_release.ps1` 可构建并输出 zip。

> **注意**
>
> - LAN/frp 跨公网稳定性取决于节点与运营商路由；遇到问题请以实际游玩反馈为准。
> - 所有联机玩家必须使用同一份编译产物；使用前请备份存档。

---

## 两种合作模式

房主可在联机大厅中自由切换玩法模式：

### 1. 执政官共控模式（Archon Mode）
- **同阵营协同，操作互不干扰**：2~3 名玩家共同管理同一个人类基地、共享资源与科技，但每位玩家拥有**完全独立的镜头视角、鼠标框选、1~8 编队与建造操作**（局内断线重同步后也会自动保留各自本地编队）。
- **适合场景**：分工运营与多线操作（一人管基建扩张、一人管部队清图与守线），也完全支持游玩原版战役、自定义地图及既有存档。

### 2. 独立基地模式（Multi-Faction Mode，v0.2.0 新增）
- **各自建城，独立经济与科技**：每位玩家拥有**各自的指挥中心、独立资源账本与科技树**，单位与建筑按玩家归属隔离，并在单位脚底渲染阵营色环、在小地图上按阵营着色区分（P1 蓝 / P2 绿 / P3 橙）。
- **多人专属大图与双出生模式**：
  - 新开生存局自动扩大地图尺寸（2 人 `360×360`，3 人 `416×416`）并保证基地间连通路径；
  - 房主可在大厅切换 **分离出生（Separated）**（各自独立区域发展再会师）或 **聚集出生（Clustered）**（近距离紧邻协同开局）。
- **多基地独立动态刷怪与生态升格**（完全遵循原版动态噪声规则，对每个玩家基地独立生效）：
  - **原版同款软减噪安全圈**：每个基地仅对指挥中心周围约 `6` 格硬清空，并在各生态原版 `MinDistanceForWeakInfected` 半径内分别执行 `-0.5` 软减噪，不同难度与生态的开局压迫感与原版保持一致；
  - **多中心渐进升格与生态倾向**：以各格子到最近基地的距离套用原版 `Medium / Strong / Powerful` 阶位门槛；外圈高阶特感（胖子/毒液/鹰身女妖）按随机种子呈现 **均衡（Balanced）/ 重甲（HeavyArmor）/ 酸蚀（Caustic）/ 猎群（SwarmHunter）** 四种变异倾向之一，并在 `>= 85` 格最外围按每 `30` 名高阶特感凝聚额外**巨人**镇守（原有巨人/变异体与原版一致外推至 `>= 70` / `>= 64` 格）。
- **多路协同尸潮与后期浓缩**：Wave 1~2 从各玩家外侧方向独立刷出，Wave 3 起按 `75% 分流 / 20% 两路合流 / 5% 全合流` 进攻；后期常规波次单路超过 `850` 只、最终波次超过 `1400` 只时，溢出低阶僵尸会自动浓缩为精英特感（最终波次额外折算巨人），兼顾高强度压迫感与联机帧率。
- **奇观众筹与资源贸易（按 `F7` 打开协作面板）**：
  - **奇观众筹**：泰坦之塔等大型功能奇观支持多人两阶段众筹共建（研究 + 建造），`The Spire` 等奇观建成后可为全队提供共享能源支持；
  - **资源互助**：支持玩家间市场转账支援（默认 20% 税率，局内有概率抽到“零税率贸易”专属市长）。
- **两种战败规则（大厅可切换）**：
  - **流亡交接（AllBasesLost）**：某位玩家最后一座指挥中心沦陷后，其剩余单位与建筑将转交存活队友接管继续战斗，全队基地失守才判负；
  - **一损俱损（AnyBaseLost）**：任意一位玩家的指挥中心失守即全队战败。

---

## 联机大厅与游戏内特性

- **主菜单直接开房**：主菜单新增【多人合作模式】入口（快捷键 `K`），支持 Steam 好友邀请直接入房，也支持**局域网 TCP 房间**（房主监听端口，客机输入 `IP/域名:端口`）与 `127.0.0.1:27099` 本地双开测试。
- **自动直连加速 + Steam 保底**：进入大厅后自动尝试局域网/虚拟组网/IPv6/UPnP/STUN UDP 直连以降低操作延迟，大厅顶部实时显示当前链路与延迟；网络受限时自动无缝回落到 Steam P2P 通道。
- **版本校验与准备门控**：联机双方 Mod 版本不一致时自动弹出告警提示；所有客机点击准备后房主即可使用原版【新建生存游戏 / 读取存档 / 自定义地图】界面开局，也支持全队重返大厅。
- **战局协同体验**：
  - 小地图实时显示队友的彩色视野框；
  - **`Alt + 左键`** 可在地面与小地图同步发送战术信号标记（Ping）；
  - 跟随玩家在游戏设置中自定义的**原版暂停快捷键**（`Standard` / `WASD` / `Custom`）或点击右上角按钮同步暂停（暂停期间可下达指令，恢复时显示 3 秒顶居中倒计时）；
  - 建造时提供本地幽灵占位框与资源预扣提示，单位下令提供即时语音反馈；
  - **市长同步**：相同游戏阶段抽取同一市长池，任一玩家选定后对端自动关闭弹窗并同步发放奖励（支持赠送单位取出与奖励建筑次数核销），不会重复或漏领；
  - 支持在局内胜负结算后全队同步退出并返回大厅。
- **多人新生存局【联机均衡】预设**：房主可在大厅切换【联机均衡】或【原版】预设，针对多人扩张速度自动调整地图大小、初始兵力与工人数量，并按面积均衡野怪与波次强度。

---

## 局域网直连（本分支新增，无需 Steam）

除 Steam P2P 之外，本分支新增一条**完全独立的原生局域网链路**（`CoopTransportMode.Lan`，明文裸 TCP，默认端口 `27099`）。不需要 Steam 登录、不需要互为好友，只要两台机器网络可达即可。

### 房主
1. 点【创建局域网房间】。
2. 房间右列会显示**房间码**（形如 `192.168.1.100:27099` 或 `26.178.89.181:27099`）。
3. 点【复制房间码】，把房间码发给队友（微信 / QQ 均可）。
4. 等队友加入后，用原版【读取存档 / 新建生存游戏 / 自定义地图】界面开局。

### 客机
1. 点【加入局域网房间…】。
2. 输入框会**自动预填剪贴板里的房间码**（粘贴功能），直接点【好的】；若未自动填入，手动粘贴房间码。
3. 连上后大厅顶部显示 `链路: LAN (地址:27099)`，点【进入准备状态】，房主即可开局。

### 支持的地址写法

| 写法 | 含义 |
| :--- | :--- |
| `192.168.1.100` | 同一局域网，默认端口 27099 |
| `192.168.1.100:27099` | 同一局域网 + 显式端口 |
| `26.178.89.181` | 虚拟局域网（Radmin VPN 等）点对点地址 |
| `240e:...` | 公网 IPv6 直连 |
| `[240e:...]:27099` | 公网 IPv6 + 显式端口 |

> 大厅顶部有【测试房主连通性】按钮，只发探测包、明确回报「可达 / 超时 / 被拒绝」及原因，连不上时优先用它排查。

### 联机方式对照

| 方式 | 入口 | 需要 Steam 登录 | 需要互为好友 | 适用场景 |
| :--- | :--- | :---: | :---: | :--- |
| **局域网直连** | 【创建局域网房间】/【加入局域网房间…】 | 否 | 否 | 同路由器 IPv4；或 Radmin/ZeroTier 等虚拟局域网；或公网 IPv6 |
| Steam 好友 | 【创建 Steam 房间】/ 接受邀请 | 是 | 是 | 异地联机（Steam 大厅做信令 + UDP 直连） |
| 同机双开测试 | 【创建本地测试房间】/【加入本地房间】 | 否 | 否 | 单机验证，带延迟/抖动/丢包模拟 |

### 局域网联机需要的第三方工具

LAN 模式是**明文裸 TCP**，本身不需要任何第三方工具，只要两台机器网络可达即可。但「局域网」只在你和朋友**在同一个路由器下**才成立；一旦异地（不同家庭、不同运营商），就需要借助虚拟局域网工具把两台机器拉进同一个私有网段。

| 工具 | 说明 | 适用 |
| :--- | :--- | :--- |
| **[Radmin VPN](https://www.radmin-vpn.com/)**（推荐） | 免费、点对点组网，有图形界面，创建/加入「网络」即可，成员获得 `26.x.x.x` 地址 | 异地联机首选，本分支实测通过 |
| **[ZeroTier](https://www.zerotier.com/)** | 免费，Web 后台建网络、授权成员，获得 `10.x.x.x` / `fd` 地址 | 异地联机 |
| **[Tailscale](https://tailscale.com/)** | 基于 WireGuard，登录即组网 | 异地联机 |
| **[Hamachi](https://vpn.net/)**（LogMeIn） | 老牌虚拟局域网 | 异地联机 |
| **蒲公英 / 贝锐** | 国内组网工具 | 异地联机 |

#### Radmin VPN 联机步骤（推荐）

1. 双方都安装 [Radmin VPN](https://www.radmin-vpn.com/) 并注册登录。
2. 一方在 Radmin VPN 里**创建网络**，另一方**加入网络**（输入网络名 + 密码）。
3. 加入后，Radmin VPN 窗口里会显示双方的 `26.x.x.x` 地址。
4. 房主进游戏点【创建局域网房间】，房间码此时会自动显示成 Radmin 地址（如 `26.178.89.181:27099`）——因为本分支**优先取虚拟网卡地址作为房间码**。
5. 房主复制房间码发给客机，客机【加入局域网房间…】粘贴即可。

#### 为什么异地直连通常必须靠 VPN 或 IPv6

很多家庭宽带处于**双层 CGNAT**：光猫 PPPoE 拿到的是运营商内网地址（`100.64.0.0/10`），运营商侧又做了一层 NAT，导致** IPv4 入站永远不可达**，在光猫/路由器上做端口映射也没用。此时 IPv4 直连必然失败，只能二选一：

- **虚拟局域网**（Radmin VPN / ZeroTier / Tailscale 等，推荐，双方都装即可）；或
- **公网 IPv6**（本分支已原生双栈监听，双方都有公网 IPv6 时可 `[240e:...]:27099` 直连）。

判断本机是否有公网 IPv6：

```powershell
Get-NetIPAddress -AddressFamily IPv6 |
  Where-Object { $_.IPAddress -notlike 'fe80*' -and $_.IPAddress -notlike 'fd*' }
```

以 `240e:` / `2408:` / `2409:` 等 `2` 开头的是公网地址；只有 `fe80::`（链路本地）或 `fd::`（ULA）说明没有公网 IPv6。

> **防火墙**：房主需放行 TCP `27099`。创建房间时 Mod 会自动尝试放行（失败会弹确认框）；手动放行命令见下方「安装步骤」第 5 步。IPv6 入站同样受该规则管辖。

---

## 两种模式交互式全景对比展示（以 900% 剧毒/酸蚀荒原为例）

为了直观对比多人扩图与刷怪平衡效果，仓库内置了两套**交互式全景对比报告**（下载仓库或本地打开 HTML 可缩放查看全图与各项统计）：

- **执政官共控模式（Archon）全景报告**：[`reports/panorama_comparison.html`](reports/panorama_comparison.html) ｜ 指标数据：[`reports/panorama_metrics.json`](reports/panorama_metrics.json)
- **独立基地模式（Multi-Faction）全景报告**：[`reports/multifaction_m4_panorama_report.html`](reports/multifaction_m4_panorama_report.html) ｜ 指标数据：[`reports/multifaction_m4_panorama_metrics.json`](reports/multifaction_m4_panorama_metrics.json)

### 1. 执政官共控模式 — VO 900% 剧毒荒原（`Seed 202604`，原版 vs 2P / 3P）

| 档位 (`NCells` / 可玩宽) | 初始单位与额外工人 | 游荡僵尸总量 | 感染村镇建筑 | 巨人 / 变异体 |
| :--- | :---: | :---: | :---: | :---: |
| **原版 Vanilla** `256` (`148`) | `4R + 1S` (`+0W`) | `15,652` | `81` | `6 / 12` |
| **执政官 2P** `280` (`164`) | `6R + 1S` (`+2W`) | `22,295` | `95` | `6 / 15` |
| **执政官 3P** `304` (`178`) | `6R + 2S` (`+3W, +1F`) | `25,952` | `115` | `9 / 18` |

| Vanilla (`256`) | Archon 2P (`280`) | Archon 3P (`304`) |
| :---: | :---: | :---: |
| ![VO Vanilla](reports/panoramas/vo_900_vanilla.jpg) | ![VO Archon 2P](reports/panoramas/vo_900_coop2p.jpg) | ![VO Archon 3P](reports/panoramas/vo_900_coop3p.jpg) |

### 2. 独立基地模式 — VO 900% 酸蚀之地（`Seed 202661`, `Pop 1.5x / 80天`，2P / 3P × 分离 / 聚集出生）

> 地图扩至 `360`（2P）/ `416`（3P），全基地均通过连通性校验、独立应用原版动态噪声安全圈（本种子实测最近僵尸 `28` 格、最近城镇 `40.7~56.4` 格），前期波次从各玩家外侧独立刷出（`W1=E,W` / `E,W,N` / `E,S,N`）。

| 配置 (`NCells` / 可玩菱形面积) | 出生间距 / 最近城镇 | 初始兵力（全队） | 游荡僵尸总量（含 Boss） | 感染村镇建筑 | 巨人 / 变异体 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **2P 分离出生** `360` (`62,370` 格) | `88.1` / `47.6` 格 | `8R + 2S` | `27,007` | `157` | `8 / 12` |
| **2P 聚集出生** `360` (`62,370` 格) | `20.4` / `40.7` 格 | `8R + 2S` | `27,728` | `157` | `8 / 12` |
| **3P 分离出生** `416` (`83,006` 格) | `74.1` / `56.4` 格 | `12R + 3S` | `34,621` | `237` | `13 / 15` |
| **3P 聚集出生** `416` (`83,006` 格) | `18.9` / `41.0` 格 | `12R + 3S` | `34,818` | `237` | `13 / 15` |

| Multi-Faction 2P 分离 (`360`) | Multi-Faction 2P 聚集 (`360`) | Multi-Faction 3P 分离 (`416`) | Multi-Faction 3P 聚集 (`416`) |
| :---: | :---: | :---: | :---: |
| ![VO MF 2P Sep](reports/panoramas_mf_m4/vo_mf2p_sep.jpg) | ![VO MF 2P Cls](reports/panoramas_mf_m4/vo_mf2p_cls.jpg) | ![VO MF 3P Sep](reports/panoramas_mf_m4/vo_mf3p_sep.jpg) | ![VO MF 3P Cls](reports/panoramas_mf_m4/vo_mf3p_cls.jpg) |

### 3. VO 900% 全模式僵尸总数与平均密度对比表（按真实可玩菱形面积，只 / 千格）

> 口径说明：`DXLevel.PlayableArea` 为等轴测屏幕坐标系正方形，对应世界格坐标中旋转 45° 的可玩菱形；下表列出可玩菱形内的常规僵尸分布（不含巨人/变异体 Boss，Boss 单独列于末列）。

| 模式 / 档位 | 真实可玩菱形 (格数) | **常规总数** | **总密度（/千格）** | 弱阶 Weak (密度) | 中阶 Med (密度) | 强阶 Str (密度) | 高阶特感 T3 (密度) | 巨人 / 变异体 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **原版 Vanilla** (`256`) | `148×148` 菱形 (`30,932`) | **`15,028`** | **`485.8`** | `6,124` (`198.0`) | `1,530` (`49.5`) | `4,268` (`138.0`) | `3,106` (`100.4`) | `6 / 12` |
| **执政官 2P** (`280`) | `164×164` 菱形 (`37,884`) | **`24,355`** | **`642.9`** | `9,380` (`247.6`) | `1,961` (`51.8`) | `7,633` (`201.5`) | `5,381` (`142.0`) | `6 / 15` |
| **执政官 3P** (`304`) | `178×178` 菱形 (`44,678`) | **`29,567`** | **`661.8`** | `11,099` (`248.4`) | `2,543` (`56.9`) | `8,681` (`194.3`) | `7,244` (`162.1`) | `9 / 18` |
| **独立基地 2P 分离** (`360`) | `210×210` 菱形 (`62,370`) | **`26,987`** | **`432.7`** | `5,695` (`91.3`) | `3,439` (`55.1`) | `4,501` (`72.2`) | `13,352` (`214.1`) | `8 / 12` |
| **独立基地 2P 聚集** (`360`) | `210×210` 菱形 (`62,370`) | **`27,708`** | **`444.3`** | `4,718` (`75.6`) | `1,988` (`31.9`) | `6,567` (`105.3`) | `14,435` (`231.4`) | `8 / 12` |
| **独立基地 3P 分离** (`416`) | `242×242` 菱形 (`83,006`) | **`34,593`** | **`416.8`** | `7,832` (`94.4`) | `4,128` (`49.7`) | `6,259` (`75.4`) | `16,374` (`197.3`) | `13 / 15` |
| **独立基地 3P 聚集** (`416`) | `242×242` 菱形 (`83,006`) | **`34,790`** | **`419.1`** | `5,846` (`70.4`) | `2,374` (`28.6`) | `7,491` (`90.2`) | `19,079` (`229.9`) | `13 / 15` |

#### VO 900% 实际外圈边界区（`d_min >= effOuterStart`）真实 T3 密度对比

| 模式 / 档位 | 全图常规总数 (总密度) | 全局 T3 总数 (密度) | 外圈边界阈值 (真实外圈格数) | **边界区真实 T3 密度（/千格）** | 巨人 / 变异体 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **原版 Vanilla** (`256`) | `15,028` (`485.8`) | `3,106` (`100.4`) | `R>=70` (`15,571` 格) | **`199.5`** | `6 / 12` |
| **执政官 2P** (`280`) | `24,355` (`642.9`) | `5,381` (`142.0`) | `R>=70` (`22,523` 格) | **`238.9`** | `6 / 15` |
| **执政官 3P** (`304`) | `29,567` (`661.8`) | `7,244` (`162.1`) | `R>=70` (`29,317` 格) | **`247.1`** | `9 / 18` |
| **独立基地 2P 分离** (`360`) | `26,987` (`432.7`) | `13,352` (`214.1`) | `R>=60` (`41,584` 格) | **`321.1`** | `8 / 12` |
| **独立基地 2P 聚集** (`360`) | `27,708` (`444.3`) | `14,435` (`231.4`) | `R>=70` (`44,165` 格) | **`326.8`** | `8 / 12` |
| **独立基地 3P 分离** (`416`) | `34,593` (`416.8`) | `16,374` (`197.3`) | `R>=60` (`54,263` 格) | **`301.8`** | `13 / 15` |
| **独立基地 3P 聚集** (`416`) | `34,790` (`419.1`) | `19,079` (`229.9`) | `R>=70` (`63,188` 格) | **`301.9`** | `13 / 15` |

---

## 玩家安装与使用指南

### 前置要求
- Steam 正版《They Are Billions》，**64 位 `TheyAreBillions.exe` v1.0.14.29**
- 联机所有玩家必须使用**完全相同**的 Mod 版本（握手会校验版本）

### 方式 A：一键安装器（推荐）

1. 下载 [`TABCoopMod_LAN_AutoInstall.bat`](https://github.com/ouanue/TABCoopMod-LAN/releases/download/v0.2.16-LAN/TABCoopMod_LAN_AutoInstall.bat)。
2. 双击运行。若 Windows 弹出「已保护你的电脑」，点**更多信息 → 仍要运行**；弹出 UAC 时点**是**。
3. 脚本会**自动定位游戏目录**、下载最新发行包、备份原配置、解压覆盖、并放行 TCP 27099 防火墙，跑完停在窗口上显示本机地址。

脚本在安装前后各做一次把关，用来避免「看起来装好了、其实还是旧版」：

- **装之前**检测 `TheyAreBillions.exe` 是否还在跑。在跑就**直接中止**——游戏运行时 `TABCoopMod.dll` 被进程锁住，`Copy-Item -Force` 可能不报错却没换成功。
- **装之后**校验 `TABCoopMod.dll` 的字节数与 SHA256，对不上会明确打印实际值、期望值和常见原因。

脚本源码在 [`scripts/TABCoopMod_LAN_installer.ps1`](scripts/TABCoopMod_LAN_installer.ps1)（`.bat` 只是把它 base64 打包成自解压引导器）。三个指纹 `$ExpectedZipSize` / `$ExpectedDllSize` / `$ExpectedDllHash` 由 [`scripts/package_release.ps1`](scripts/package_release.ps1) 打完包后**自动回填**，并顺带重新生成 `.bat`；指纹为空时安装器降级为「只校验文件已就位 + 打印 SHA256」，不会误报版本不符。

### 方式 B：手动解压

1. 完全关闭游戏。
2. 在 Steam 中右键《They Are Billions》→ **管理** → **浏览本地文件**，打开游戏根目录。
3. **（可选）在游戏目录外备份**原有的 `TheyAreBillions.exe.config`（**注意：切勿在游戏根目录下保留 `.bak` / `.ori` 等后缀文件**，否则会触发游戏原版根目录文件名校验；旧版遗留的 `.config.bak` 会在新版启动时自动迁移至 `TABCoopMod_Logs\ConfigBackup\`）。
4. 下载 [`TABCoopMod-v0.2.16-LAN.zip`](https://github.com/ouanue/TABCoopMod-LAN/releases/download/v0.2.16-LAN/TABCoopMod-v0.2.16-LAN.zip)，把其中文件**全部解压到游戏根目录**，提示覆盖 `TheyAreBillions.exe.config` 时选是。
5. 以管理员 PowerShell 放行防火墙（**走局域网/异地直连时关键**，否则队友连不上；纯 Steam P2P 可跳过）：

   ```powershell
   New-NetFirewallRule -DisplayName "They Are Billions LAN" `
     -Direction Inbound -Protocol TCP -LocalPort 27099 -Action Allow
   ```

6. 通过 Steam 正常启动游戏，主菜单出现【多人合作模式】按钮即安装成功。

### 快速开黑流程

1. 主菜单点击【多人合作模式】（或按 `K`）。
2. **房主**：点击【创建 Steam 房间】或【创建局域网房间】，在顶部选择模式（**执政官** / **独立基地**）、出生方式（分离/聚集）与战败规则（流亡交接/一损俱损）；局域网房间需填写监听端口（默认 `27099`），开房后直接点【复制房间码】发给队友。
3. **客机**：接受 Steam 邀请，或点击【加入局域网房间…】粘贴房间码 / 输入 `IP:端口` / `域名:端口`（支持 SakuraFRP / frp，IPv6 写作 `[地址]:端口`）后，点击【准备就绪】。
4. 全员准备后，房主点击【选择地图 / 开始游戏】，使用原版界面新开生存局、战役或读档即可同步进入战局。
5. 若使用**独立基地模式**，局内可随时按 **`F7`** 打开奇观众筹与资源贸易面板。

### 卸载

关闭游戏后删除根目录下的 `TABCoopMod.dll`、`TABCoopMod.pdb`、`0Harmony.dll`、`steam_appid.txt`、`TABCoopMod.log`、`TABCoopMod_Logs\`、`TABCoopMod_使用说明.txt`，再用游戏目录外的原版备份（或 `TABCoopMod_Logs\ConfigBackup\TheyAreBillions.exe.config.vanilla`）覆盖还原 `TheyAreBillions.exe.config`；也可直接用 Steam「验证游戏文件完整性」恢复。

---

## 常见问题

| 现象 | 原因与处理 |
| :--- | :--- |
| 客机提示「连接超时」 | ① 房主没点【创建局域网房间】；② 防火墙未放行 TCP 27099；③ 填的地址不可达（异地填了房主家内网地址）。先用【测试房主连通性】定位 |
| 连接被拒绝 | 房主在线但 27099 没监听，多半是房主还没开房 |
| 双方版本不一致弹窗 | 两端 Mod 版本不同，需同步更新到同一版（本版握手串为 `0.2.16-LAN`，与上游任何版本都不互通） |
| `ping` 不通但游戏能连 | Windows 默认拦截 ICMP，属正常，以 TCP 探测为准 |
| 大厅只显示 `fe80::` / `fd::` | 本机无公网 IPv6，异地联机请改用虚拟局域网 |
| 房间码显示的是内网地址、异地连不上 | 异地联机需先加入同一虚拟局域网（Radmin 等），房间码会变为 `26.x.x.x` |
| 快照进度卡在 99% | 上游 `v0.2.16` 已修复 `DirectFastPath` SACK 偏移误删导致的卡死；若仍出现，按【手动同步 (F9)】让客机重新请求快照 |
| 联机每隔一两分钟就「卡一下 / 断线重连」 | 这是锁步失步后的**自动快照重建**（日志 `Auto-resync / MissingOnClient`），不是掉线。根因在引擎 `DXVision.dll` 的 `DXHelper_Task.For`：它按核数把循环体切块多线程执行，共享累加器与 broadphase 访问顺序随调度变化，两台机器浮点舍入不同，逐 tick 累积成位置漂移。本分支用 Harmony 在确定性沙箱内把三个 `For` 重载改成串行循环（含物理 Loop 1），并叠加 `v6.4` 亚格位置微修正通道；上游侧另已并入 `v0.2.15` 的确定性加固与僵尸中点消除器。详见 [`docs/21_LAN_MULTIPLAYER.md`](docs/21_LAN_MULTIPLAYER.md) |
| 联机时只有十几帧 | 锁步帧率由「每帧跑几个逻辑 tick」决定，与显卡/网络无关。为了消除失步把引擎并行循环序列化了，代价是 17k 实体后期存档约 12~17fps。想要更高帧率可设环境变量 `TABCOOP_SERIALIZE_LOGIC=0`，只关掉**逻辑 tick** 的串行化；物理串行不能关，关掉必然漂移 |
| 联机仍每几分钟重建一次快照 | 异步 tick 重叠默认关闭（只有 `TABCOOP_ENABLE_ASYNC_TICK=1` 才开）。重叠会让逻辑 tick 在 `_TaskLogic` 续体线程上跑引擎 `UpdateGameLogic`，与主线程渲染 pass 交错，实体位置采样时刻由每台机器的线程调度决定 —— 实时联机表现为每段 60~200 tick 内出现亚像素漂移。日志里 `MATCH … phys=A/B` 两数相同、且没有 `PHYS-UPDATES-MISMATCH`，说明两端物理步进一致，问题不在物理步数 |
| 独立基地模式怎么开协作面板 | 局内按 **`F7`**，可切「奇观众筹」与「资源贸易」两个标签页 |
| DLL 文件属性里的版本号是 `0.1.5.0` | 这是**程序集版本**，被 `TheyAreBillions.exe.config` 的 `appDomainManagerAssembly` 钉死为 `0.1.5.0`，不能改；对外发行与握手的版本号是 `v0.2.16-LAN` |

---

## 开发者构建与文档索引

<details>
<summary>展开查看：源码构建命令、目录结构与技术文档</summary>

### 环境要求与构建命令
- Windows x64 + PowerShell + .NET SDK（Mod 目标框架 `net46` / `x64`，MCP 服务端 `net10.0`）+ 本机 Steam 版《They Are Billions》

```powershell
# 1. 首次克隆后，从本机游戏主程序导出编译期只读引用库到 lib/（不修改游戏文件）
#    ⚠ 必须用 Windows PowerShell 5.1（powershell.exe），不能用 pwsh
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/extract_sdk.ps1

# 2.（推荐）构建 Release：自动重定向用户目录、清代理、校验产物符号
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build_lan.ps1

# 3. 打包玩家发行 zip（输出到 dist/）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/package_release.ps1

# （可选）开发机部署/卸载到本机游戏目录（部署前请确保游戏已关闭）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/install_mod.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/uninstall_mod.ps1
```

- Mod 主工程目标框架 `net46` / `x64`；`lib/` 必须位于仓库根（csproj 引用是 `..\..\lib\`）。
- 详细说明见 [`docs/21_LAN_MULTIPLAYER.md`](docs/21_LAN_MULTIPLAYER.md)（改造动机、逐处改动、双栈实现、已知限制）与 [`docs/00_DEV_GUIDE.md`](docs/00_DEV_GUIDE.md)（工程铁律与工具链规范）。

### 目录结构
```text
TABCoopMod/
├── README.md                           # 项目简介、玩法特性与玩家使用指南
├── docs/                               # 工程规范、架构设计、协议与验收报告
├── scripts/                            # SDK 提取、构建部署、打包与双开回归测试脚本
├── lib/                                # 本地提取的只读引用程序集（由 extract_sdk.ps1 生成，已 gitignore）
└── src/
    ├── TABCoopMod/                     # Mod 主工程 (.NET Framework 4.6, x64)
    └── TABCoopMod.Mcp/                 # 独立自动化控制/MCP stdio 服务端 (.NET 10)
```

### 技术文档索引
| 文档 | 内容说明 |
| :--- | :--- |
| [`docs/00_DEV_GUIDE.md`](docs/00_DEV_GUIDE.md) | 工程铁律、CLR / HarmonyX 踩坑手册与工具链规范 |
| [`docs/01_PRD_AND_GAMEPLAY.md`](docs/01_PRD_AND_GAMEPLAY.md) | 执政官模式玩法设计、状态划分与协同规则 |
| [`docs/02_ARCHITECTURE_DESIGN.md`](docs/02_ARCHITECTURE_DESIGN.md) | 注入机制、确定性沙盒、指令回放与内存快照流 |
| [`docs/03_REVERSE_ENGINEERING_MAP.md`](docs/03_REVERSE_ENGINEERING_MAP.md) | 逆向符号映射表与原生引擎行为说明 |
| [`docs/04_NETWORK_PROTOCOL.md`](docs/04_NETWORK_PROTOCOL.md) | 传输抽象、`DirectFastPath` UDP 升级、包头协议、`NetCommand` 与 `StateHasher` v3 |
| [`docs/05_DEVELOPMENT_ROADMAP.md`](docs/05_DEVELOPMENT_ROADMAP.md) | 分阶段里程碑与源码交付物清单 |
| [`docs/06_PROJECT_STATUS.md`](docs/06_PROJECT_STATUS.md) | 版本演进总览、当前门禁实测状态与下一步待办 |
| [`docs/07_TESTING_AND_MCP.md`](docs/07_TESTING_AND_MCP.md) | 自动化回放验证、Chaos 故障注入、异构算力测试与控制通道指南 |
| [`docs/08_RTS_SYNC_COMPARISON_AND_FUTURE_OPTIMIZATIONS.md`](docs/08_RTS_SYNC_COMPARISON_AND_FUTURE_OPTIMIZATIONS.md) | 经典 RTS 同步机制对比与后续优化评估 |
| [`docs/09_MULTIPLAYER_BALANCE_DESIGN.md`](docs/09_MULTIPLAYER_BALANCE_DESIGN.md) | 多人执政官生存新局平衡性设计与数值模型 |
| [`docs/10_STEAM_P2P_TEST_ANALYSIS_AND_OPTIMIZATION_PLAN.md`](docs/10_STEAM_P2P_TEST_ANALYSIS_AND_OPTIMIZATION_PLAN.md) | Steam P2P 跨机实测分析与四阶段优化方案 |
| [`docs/11_SYNC_OWNERSHIP_AND_VISUAL_SMOOTHING.md`](docs/11_SYNC_OWNERSHIP_AND_VISUAL_SMOOTHING.md) | 控制权差分对齐与单位移动全场景视觉插值平滑方案 |
| [`docs/12_STEAM_P2P_BUGS_AND_FIXES_20261116.md`](docs/12_STEAM_P2P_BUGS_AND_FIXES_20261116.md) | Steam P2P 实测 Bug 排查与修复记录（`v0.1.2` / `v0.1.3`） |
| [`docs/13_ASYNC_ALIGNMENT_AND_RESYNC_OPTIMIZATION_PLAN.md`](docs/13_ASYNC_ALIGNMENT_AND_RESYNC_OPTIMIZATION_PLAN.md) | 对齐重载频率优化、异步增量修补设计与视觉平滑规划 |
| [`docs/14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md`](docs/14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md) | 独立基地（多阵营）合作模式策划决策、技术架构与路线图 |
| [`docs/15_STEAM_P2P_BUGS_AND_FIX_PLAN_20261120.md`](docs/15_STEAM_P2P_BUGS_AND_FIX_PLAN_20261120.md) | Steam P2P 多阵营实测 Bug 排查与修复方案（`v0.2.1`：编队/A键/DirectFastPath/Proyectile） |
| [`docs/16_ZOMBIE_PROMOTION_BTK_AND_DENSITY_OPTIMIZATION.md`](docs/16_ZOMBIE_PROMOTION_BTK_AND_DENSITY_OPTIMIZATION.md) | 僵尸晋升、BTK 阈值与密度优化 |
| [`docs/17_STEAM_P2P_BUGS_AND_PERF_ANALYSIS_20261121.md`](docs/17_STEAM_P2P_BUGS_AND_PERF_ANALYSIS_20261121.md) | Steam P2P 多阵营实测 Bug 与性能剖析（`v0.2.2`~`v0.2.4`） |
| [`docs/18_MULTIFACTION_PERF_NET_AND_MULTITHREADING_DESIGN.md`](docs/18_MULTIFACTION_PERF_NET_AND_MULTITHREADING_DESIGN.md) | 多阵营性能、协议压缩与确定性并行设计 |
| [`docs/19_DETERMINISTIC_RNG_AND_FORK_JOIN_MULTICORE_PLAN.md`](docs/19_DETERMINISTIC_RNG_AND_FORK_JOIN_MULTICORE_PLAN.md) | 全局无状态 RNG、专职模拟副核与 fork-join 多核方案 |
| [`docs/20_EXTREME_SWARM_SIMPLIFICATION_AND_TASK_SPLITTING_PLAN.md`](docs/20_EXTREME_SWARM_SIMPLIFICATION_AND_TASK_SPLITTING_PLAN.md) | 极限尸潮简化与任务拆分（Stage 4A~4D） |
| [`docs/21_LAN_MULTIPLAYER.md`](docs/21_LAN_MULTIPLAYER.md) | **本分支新增**：局域网原生联机改造动机、传输复用、双栈 IPv6、房间码与已知限制 |
| [`docs/21_BASE_TELEPORT_FIX_AND_DETERMINISM_AUDIT_20261129.md`](docs/21_BASE_TELEPORT_FIX_AND_DETERMINISM_AUDIT_20261129.md) | 上游 `v0.2.15`：基地传送失步根因审计与确定性加固清单（L1-L5/H3/M1/M3/M4） |
| [`docs/archive/`](docs/archive/SESSION_CHANGELOG_S1_TO_S6.md) | 早期深度根因复盘与会话 1~6 历史演进日志 |

