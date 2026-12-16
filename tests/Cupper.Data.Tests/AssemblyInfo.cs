using Xunit;

// このアセンブリのテストは CupperHome.SetRoot / CryptoUtil / 環境変数などの
// プロセス全体で共有される静的状態を書き換える。テストクラスを並列実行すると
// 互いのルート/鍵設定を壊すため、アセンブリ全体で並列実行を無効化する。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
