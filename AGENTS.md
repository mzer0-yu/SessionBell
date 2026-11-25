# 发布 SessionBell

- 每次对外发布先提高 `VERSION` 中的版本号，再更新 `CHANGELOG.md`。使用 SemVer，修复提高补丁号，兼容的新功能提高次版本号。
- 发布前运行 `node --test tests/*.test.cjs` 并验证 Windows 构建。构建产物中的 `VERSION` 须与源码一致。
- 在通过验证的提交上创建与 `VERSION` 一致的 `v<版本号>` 标签，再用该标签创建 GitHub Release。发布说明须与对应变更日志一致。已发布版本的标签保持原样。
