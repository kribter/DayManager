using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DayManager.Data.Migrations
{
    /// <summary>
    /// 数据修复：把 policy_settings 里旧格式的 Id（32 位无连字符）规范成 EF 现在写入的
    /// 36 位带连字符大写格式。
    ///
    /// 【为什么要有这个迁移】
    /// 2026-12-23 21:00 左右发现：设置里切深浅时界面闪一下又回浅色，crash 日志里有一条
    /// 「切换界面主题」DbUpdateConcurrencyException。查库发现 app.theme 这一行的
    /// Id 是 'DE37CBD692424FBB8B699D21477A897E'（32 位、无连字符），而其余 157 行
    /// 和所有其他表都是 36 位带连字符的大写 GUID。
    /// 按 Key 能读到它，但 EF 更新时 WHERE Id = 'de37cbd6-…'（36 位小写）匹配不到，
    /// UPDATE 影响 0 行 → 抛并发异常 → 选择存不进去。只有 policy_settings 出现过
    /// 这一种旧格式（逐表查过），所以只规范这张表。
    ///
    /// 这里只动长度正好 32 且不带连字符的行；36 位的行一条不碰。新写入不会产生旧格式。
    /// </summary>
    public partial class NormalizeLegacyPolicyIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "UPDATE policy_settings "
                + "SET Id = substr(Id, 1, 8) || '-' || substr(Id, 9, 4) || '-' || substr(Id, 13, 4) "
                + "|| '-' || substr(Id, 17, 4) || '-' || substr(Id, 21, 12) "
                + "WHERE length(Id) = 32 AND Id NOT LIKE '%-%';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // 纯数据修复，不回退：把 36 位 Id 再改回 32 位只会让旧 bug 回来。
        }
    }
}
