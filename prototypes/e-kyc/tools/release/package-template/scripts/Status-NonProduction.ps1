param([int]$WebPort = 4400, [int]$ApiPort = 5480, [int]$ProcessingPort = 8400)
foreach ($u in "http://127.0.0.1:$ProcessingPort/health", "http://localhost:$ApiPort/health/live", "http://localhost:$ApiPort/health", "http://localhost:$WebPort/") {
  try { $r = Invoke-WebRequest $u -UseBasicParsing -TimeoutSec 5; "{0}  {1}" -f $r.StatusCode, $u } catch { "DOWN  $u  ($($_.Exception.Message))" }
}
