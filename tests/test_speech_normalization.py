import runpy
import unittest
from pathlib import Path


normalize = runpy.run_path(str(Path(__file__).resolve().parents[1] / "model-auditions/speak.py"))[
    "normalize_for_speech"
]


class SpeechNormalizationTests(unittest.TestCase):
    def test_cpu_usage_as_percentage(self):
        cases = {
            "CPU 占用降到百分之三十七点五": "C P U 占用率降到百分之三十七点五",
            "CPU占用为 37.5%": "C P U 占用率为百分之三十七点五",
            "CPU 占用从 50% 降到 37.5%": "C P U 占用率从百分之五十降到百分之三十七点五",
            "CPU 占用率是 8%": "C P U 占用率是百分之八",
            "CPU 占用两个核心": "C P U 占用两个核心",
            "GPU 占用 37.5%": "G P U 占用百分之三十七点五",
        }
        for text, spoken in cases.items():
            with self.subTest(text=text):
                self.assertEqual(normalize(text), spoken)

    def test_mixed_punctuation(self):
        cases = {
            "API, 已通过": "A P I，已通过",
            "检查 API?! 然后复验": "检查 A P I？然后复验",
            "检查 CPU, （继续测温）": "检查 C P U，（继续测温）",
            "「检查完毕」; 继续": "「检查完毕」；继续",
            "还在看 U.S.版本": "还在看 U.S.版本",
            "This is fine; proceed, please.": "This is fine; proceed, please.",
        }
        for text, spoken in cases.items():
            with self.subTest(text=text):
                self.assertEqual(normalize(text), spoken)

    def test_status_codes_signs_and_rates(self):
        cases = {
            "返回 HTTP 404: 继续排查": "返回 H T T P 四零四：继续排查",
            "累计 404 次": "累计四百零四次",
            "波动 ±0.5%": "波动正负百分之零点五",
            "读数 −.5 μs": "读数负零点五微秒",
            "测得 3~5 dB、60 fps": "测得三到五分贝、每秒六十帧",
            "转速 1200 rpm": "转速每分钟一千二百转",
            "峰值 2.5 GB/s": "峰值每秒二点五 G B",
            "共 １２，５００ 条": "共一万二千五百条",
            "延迟 0.37 ms": "延迟零点三七毫秒",
        }
        for text, spoken in cases.items():
            with self.subTest(text=text):
                self.assertEqual(normalize(text), spoken)

    def test_technical_names_and_numbers(self):
        cases = {
            "试了 .NET、Node.js 和 C++": "试了 dot net、Node J S 和 C plus plus",
            "C# 与 CI/CD 都通过": "C sharp 与 C I C D 都通过",
            "延迟 .5 ms": "延迟零点五毫秒",
            "波动 -.5%": "波动负百分之零点五",
            "延迟 3~5 ms": "延迟三到五毫秒",
            "在 20%~35% 范围": "在百分之二十到百分之三十五范围",
            "v1.2.3. 已部署": "V 一点二点三。已部署",
            "到 14:05 再跑": "到十四点零五分再跑",
        }
        for text, spoken in cases.items():
            with self.subTest(text=text):
                self.assertEqual(normalize(text), spoken)

    def test_engineering_readings_and_context(self):
        cases = {
            "GitHub 上的 ASP.NET 项目": "Git Hub 上的 A S P dot net 项目",
            "OpenAI、SQLite 和 OAuth": "Open A I、S Q L lite 和 O auth",
            "试了 C＃ 和 IPv6": "试了 C sharp 和 I P 六",
            "端口：8080 已打开": "端口八零八零已打开",
            "工单 8080 已关闭": "工单八千零八十已关闭",
            "port 65535 已启用": "port 六五五三五已启用",
            "误差 1.2e-3 mm": "误差一点二乘以十的负三次方毫米",
            "电压 3.3 V，电容 10 mAh": "电压三点三伏，电容十毫安时",
            "扭矩 4 N·m，面积 8 mm²": "扭矩四牛顿米，面积八平方毫米",
            "温度 68℉，压力 2.5 kPa": "温度六十八华氏度，压力二点五千帕",
            "成功率>=99.5%": "成功率大于等于百分之九十九点五",
            "2026 年 14:00 开始": "二零二六年十四点整开始",
            "2026/11/30 7:00:05": "二零二六年十一月三十日七点零分零五秒",
            "核对完毕……继续": "核对完毕，继续",
            "API 开始检查...": "A P I 开始检查。",
        }
        for text, spoken in cases.items():
            with self.subTest(text=text):
                self.assertEqual(normalize(text), spoken)

    def test_currency_fraction_and_borrowed_terms(self):
        cases = {
            "费用 CNY 120.50，预算 USD 120.50": "费用一百二十元五角，预算一百二十美元五十美分",
            "账单 RMB 1,200.05": "账单一千二百元零五分",
            "减少 cny -0.05": "减少负五分",
            "成本 USD 0.015": "成本零点零一五美元",
            "价格 JPY 1200": "价格一千二百日元",
            "金额 $120.50": "金额 $一百二十点五零",
            "有 1/2 的任务完成": "有二分之一的任务完成",
            "已完成 3/4": "已完成四分之三",
            "日期 2026/11/30、目录 /1/2/data": "日期二零二六年十一月三十日、目录 /一/二/data",
            "版本窗口 3/4": "版本窗口 3/4",
            "进度 1/0 的写法无效": "进度 1/0 的写法无效",
            "验证 B2B、O2O 和 P2P": "验证 B to B、O to O 和 P to P",
        }
        for text, spoken in cases.items():
            with self.subTest(text=text):
                self.assertEqual(normalize(text), spoken)
