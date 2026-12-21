# 示例图库

`demo-gallery/` 包含 30 张由 [生成脚本](../scripts/generate_demo_gallery.py) 使用 Pillow + NumPy 程序绘制的原创插画图片（非下载素材、无第三方版权），用于体验图库的排序、筛选、预览与元数据展示。

- 4 个来源文件夹：`旅行`（9）、`城市`（5）、`手机相册`（7）、`收藏`（9）。
- 28 张 JPEG（绝大多数为 1600×1066 或 1066×1600，其中一张色彩设计稿为 1400×960）以及 2 张普通 RGB 设计稿 PNG（1280×800、1080×1350）。透明 PNG 与 Alpha 保留由 `tests/fixtures/alpha.png` 自动化验证。
- 手机相册照片带 EXIF 拍摄时间、Xiaomi 机型、GPS 坐标与 ISO；部分风景照片带不同相机、GPS。文件 mtime 被设置为拍摄日期，便于观察“修改日期”排序。
- `极光 2.jpg` 与 `极光 10.jpg` 用来验证自然名称排序（2 应在 10 前）。
- 所有图片为演示数据，不包含任何个人照片或真实位置隐私。

重新生成：

```powershell
python scripts/generate_demo_gallery.py
```

生成脚本需要 Pillow 和 NumPy；应用本身不需要 Python。
