-- SciFile 内置默认忽略规则补充（v2）：
-- 为已有与新建项目库补种科研工具缓存、其它版本库目录与 Windows/macOS 系统垃圾的默认排除规则。
-- INSERT OR IGNORE 幂等；此前被手动删除的内置规则会在升级时按默认规则补回，可在「目录与忽略规则」中停用。
INSERT OR IGNORE INTO ignore_rules (rule_type, rule_key, note, is_enabled, created_at) VALUES
    ('default', '.ipynb_checkpoints', 'Built-in default ignore rule', 1, CAST(strftime('%s', 'now') AS INTEGER)),
    ('default', '.svn', 'Built-in default ignore rule', 1, CAST(strftime('%s', 'now') AS INTEGER)),
    ('default', '.hg', 'Built-in default ignore rule', 1, CAST(strftime('%s', 'now') AS INTEGER)),
    ('default', '.vs', 'Built-in default ignore rule', 1, CAST(strftime('%s', 'now') AS INTEGER)),
    ('default', '.idea', 'Built-in default ignore rule', 1, CAST(strftime('%s', 'now') AS INTEGER)),
    ('default', '__MACOSX', 'Built-in default ignore rule', 1, CAST(strftime('%s', 'now') AS INTEGER)),
    ('default', 'Thumbs.db', 'Built-in default ignore rule', 1, CAST(strftime('%s', 'now') AS INTEGER)),
    ('default', 'ehthumbs.db', 'Built-in default ignore rule', 1, CAST(strftime('%s', 'now') AS INTEGER)),
    ('default', 'desktop.ini', 'Built-in default ignore rule', 1, CAST(strftime('%s', 'now') AS INTEGER)),
    ('default', '.DS_Store', 'Built-in default ignore rule', 1, CAST(strftime('%s', 'now') AS INTEGER));
