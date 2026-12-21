#!/usr/bin/env bash
# Reads `dotnet test` output and shows each failed test, with its message, on
# the run's summary page in GitHub.
tr -d '\r' < "$1" | awk '
  function show() { if (name != "") print "::error title=" name "::" (text == "" ? "failed" : text); name = ""; text = ""; on = 0 }
  /^ +Failed [A-Za-z]/ { show(); name = $2; next }
  /^ +(Passed|Skipped) [A-Za-z]/ { show(); next }
  /^ +Stack Trace:/ { on = 0; next }
  /^ +Error Message:/ { on = 1; next }
  on && name != "" { text = text (text == "" ? "" : "%0A") $0 }
  END { show() }'
