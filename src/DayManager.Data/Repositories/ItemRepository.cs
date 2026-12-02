using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Repositories;

/// <summary>
/// 日程的读写封装。
///
/// 【为什么单独抽一层 Repository，而不是在界面代码里直接写 db.Items.Where(...)】
/// 三个理由，每一个在后面都会兑现：
///   1. 两端共用。手机和电脑要显示同样的"今日清单"，判定逻辑必须有唯一一处定义，
///      否则迟早出现"手机上显示了，电脑上没显示"这种最难查的问题。
///   2. 服务端也要用。M2 做同步时，API 接口会直接调用这里的方法，不重写一遍逻辑。
///   3. 状态流转的规则在这里集中保证。像"StartedAt 只能写一次"这种事，
///      如果散落在各个按钮的事件里，迟早有某个地方漏掉，而漏掉是静默的——数据错了你看不出来。
/// </summary>
public partial class ItemRepository
{
    // 【文件地图】2026-12-02 拆分：这个类上千行了，改一处要读半小时。
    //   本文件         —— 字段、构造、以及下面这张地图
    //   DayList.cs     —— 读：今日/复习/跳过/常驻/阶段清单 + 完成统计与 IsHiddenOn
    //   Daily.cs       —— 建与改形态：AddToDay / 容器 / 每天实例 / 期限 / 通用 Add
    //   Status.cs      —— 五态流转 + 计时段的开合（StartedAt 只写一次那条规矩在这）
    //   Timer.cs       —— 启动/暂停、勾完成（跑表类）
    //   Edit.cs        —— 改期 / 改截止 / 改名 / 改重要 / 详情 / 时间表
    //   Misc.cs        —— 搜索 / 最小步骤 / 软删 / 每天链 / 日期换算
    // 分部类不改任何调用点，只是为了「想改什么就打开哪个文件」。

    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public ItemRepository(IDbContextFactory<AppDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }
}
