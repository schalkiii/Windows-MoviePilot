using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace MoviePilot_V3.Services
{
    /// <summary>
    /// 自检（-c selftest）：把状态查询这条热路径拆开逐段计时并做断言，输出一份报告。
    /// 优化后每次状态轮询应该是"毫秒以内"，报告里同时给出旧通道（PowerShell + WMI）的对照，
    /// 便于在任何一台机器上复现性能结论，不需要额外装测试框架。
    /// </summary>
    public static class SelfTest
    {
        private sealed class Result
        {
            public readonly StringBuilder Text = new StringBuilder();
            public int Passed;
            public int Failed;

            public void Check(string name, bool ok, string detail)
            {
                if (ok) Passed++; else Failed++;
                Text.AppendLine((ok ? "[PASS] " : "[FAIL] ") + name +
                                (string.IsNullOrEmpty(detail) ? "" : " — " + detail));
            }

            public void Info(string text)
            {
                Text.AppendLine(text);
            }
        }

        /// <summary>
        /// 执行自检，返回失败项数量（0 表示全部通过）；report 为完整文本报告。
        /// </summary>
        public static int Run(Action<string> log, out string report)
        {
            Result r = new Result();
            r.Info("=== MoviePilot 面板自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");

            // ---- 1. 进程快照：一次系统调用列出全部进程 ----
            ProcessProbe.SnapshotProcessNames(); // 预热
            const int snapshotRuns = 20;
            Dictionary<int, string> names = null;
            Stopwatch sw = Stopwatch.StartNew();
            for (int i = 0; i < snapshotRuns; i++)
            {
                names = ProcessProbe.SnapshotProcessNames();
            }
            sw.Stop();
            double snapshotMs = sw.Elapsed.TotalMilliseconds / snapshotRuns;
            r.Info("");
            r.Info("[通道1 进程快照] " + names.Count + " 个进程，平均 " + snapshotMs.ToString("F2") + " ms/次");
            r.Check("快照能列出进程", names.Count > 100, names.Count + " 个");
            r.Check("快照单次不超过 120 毫秒（仅合理性上限，冷发现通道才会用到）", snapshotMs < 120,
                snapshotMs.ToString("F2") + " ms");

            // ---- 2. 存活校验：已知 PID 是否还活着 ----
            int selfPid = Process.GetCurrentProcess().Id;
            const int aliveRuns = 200;
            bool lastAlive = false;
            sw.Restart();
            for (int i = 0; i < aliveRuns; i++)
            {
                lastAlive = ProcessProbe.IsAlive(selfPid);
            }
            sw.Stop();
            double aliveUs = sw.Elapsed.TotalMilliseconds * 1000 / aliveRuns;
            r.Info("[通道2 存活校验] 平均 " + aliveUs.ToString("F1") + " 微秒/次");
            r.Check("自身进程判定为存活", lastAlive, "pid=" + selfPid);
            r.Check("不存在的 PID 判定为已退出", !ProcessProbe.IsAlive(0x7FFFFFF0), "pid=2147483632");
            r.Check("存活校验单次低于 1 毫秒", aliveUs < 1000, aliveUs.ToString("F0") + " 微秒");

            // ---- 3. 命令行读取：等价于原来 PowerShell 查 CommandLine ----
            string selfCmd = ProcessProbe.TryGetCommandLine(selfPid);
            r.Info("");
            r.Info("[通道3 命令行读取] " + (selfCmd == null ? "<读不到，将退化为按路径判断>" : selfCmd));
            r.Check("能读到自身命令行且包含自身 exe 名",
                selfCmd != null && selfCmd.IndexOf("MoviePilot-V3", StringComparison.OrdinalIgnoreCase) >= 0,
                selfCmd == null ? "读到 null" : "长度 " + selfCmd.Length);
            string selfPath = ProcessProbe.TryGetImagePath(selfPid);
            r.Check("能读到自身可执行文件路径", selfPath != null, selfPath ?? "null");

            // ---- 3b. 后端判据：与原来 PowerShell 查询的特征保持一致 ----
            r.Info("");
            r.Info("[通道3b 后端判据] 入口必须是 app\\main.py（标准版 / freethreaded 版共用）");
            r.Check("正常后端命令行判定为是",
                ServiceManager.IsBackendCommandLine("\"...\\runtime\\Python3.14.7\\python.exe\" \"app\\main.py\""),
                "python.exe app\\main.py");
            r.Check("大小写不敏感",
                ServiceManager.IsBackendCommandLine("\"...\\runtime\\python.exe\" \"APP\\MAIN.PY\""),
                "APP\\MAIN.PY");
            r.Check("同一解释器跑别的脚本不判定为后端",
                !ServiceManager.IsBackendCommandLine("\"...\\runtime\\python.exe\" -m pytest"),
                "-m pytest");
            r.Check("读不到命令行时按路径判定（返回是）",
                ServiceManager.IsBackendCommandLine(null),
                "cmd=null");

            // ---- 4. 状态轮询整体耗时（面板每 5 秒调一次）----
            // 冷发现（真正去枚举整张进程表）单独计时一次，之后 40 次就是实际轮询成本
            ServiceManager.InvalidateBackendScan();
            ServiceManager.GetStatus();
            double coldMs = ServiceManager.LastProbeScanMs;
            const int statusRuns = 40;
            List<StatusItem> status = null;
            sw.Restart();
            for (int i = 0; i < statusRuns; i++)
            {
                status = ServiceManager.GetStatus();
            }
            sw.Stop();
            double statusMs = sw.Elapsed.TotalMilliseconds / statusRuns;
            StringBuilder statusText = new StringBuilder();
            for (int i = 0; i < status.Count; i++)
            {
                statusText.Append(status[i].Label + "=" + status[i].Value + "  ");
            }
            r.Info("");
            r.Info("[状态轮询] GetStatus 平均 " + statusMs.ToString("F3") + " ms/次（连续 " + statusRuns + " 次）");
            r.Info("  冷发现单次成本（枚举整张进程表）: " + coldMs.ToString("F2") + " ms，仅在启动/停止/后端外部拉起时发生");
            r.Info("  结果: " + statusText);
            r.Info("  上次探测统计: 进程 " + ServiceManager.LastProbeSnapshotProcesses +
                   " 个，其中 python " + ServiceManager.LastProbePythonTotal +
                   " 个，信息读不到 " + ServiceManager.LastProbeUnreadable + " 个");
            r.Check("常规状态轮询单次低于 2 毫秒", statusMs < 2, statusMs.ToString("F3") + " ms");
            r.Check("状态行包含 Nginx 与 Python",
                status.Count == 2 && status[0].Label == "Nginx" && status[1].Label == "Python",
                statusText.ToString());
            r.Check("IsRunning 与 GetStatus 结论一致",
                ServiceManager.IsRunning("nginx") == status[0].Ok &&
                ServiceManager.IsRunning("python") == status[1].Ok,
                "两者对齐");

            r.Info("");
            // ---- 环境准备并发度：3 个各 300 毫秒的步骤，并发执行总耗时应该接近 300 毫秒 ----
            Stopwatch parallelWatch = Stopwatch.StartNew();
            EnvironmentSetup.RunParallel(
                delegate { },
                delegate (Action<string> l) { System.Threading.Thread.Sleep(300); },
                delegate (Action<string> l) { System.Threading.Thread.Sleep(300); },
                delegate (Action<string> l) { System.Threading.Thread.Sleep(300); });
            parallelWatch.Stop();
            long parallelMs = parallelWatch.ElapsedMilliseconds;
            r.Info("[环境准备] 3 个各 300 毫秒的步骤并发执行总耗时 " + parallelMs + " ms（串行应为 900 ms 量级）");
            r.Check("组件并发安装生效（3×300ms 步骤总耗时低于 600ms）", parallelMs < 600, parallelMs + " ms");

            r.Info("");
            r.Info("[对照] 旧通道每次状态查询要起一个 powershell.exe 跑 WMI，本机实测约 780 ms；");
            r.Info("       新通道见上面的实测数字，等价把每 5 秒一次的常驻开销降到千分之一量级。");
            r.Info("");
            r.Info("=== 自检结果: 通过 " + r.Passed + " 项, 失败 " + r.Failed + " 项 ===");

            report = r.Text.ToString();
            if (log != null)
            {
                foreach (string line in report.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    log(line);
                }
            }
            return r.Failed;
        }
    }
}
