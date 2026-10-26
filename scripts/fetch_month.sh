#!/usr/bin/env bash
# Usage: scripts/fetch_month.sh YYYY-MM [OUTDIR]
# Downloads one month of Chicago 311 service requests (dataset v6vf-nfxy) from the city's Socrata API as CSV,
# 50,000 rows per page, ordered by request number so pages never overlap.
set -euo pipefail
month="${1:?usage: fetch_month.sh YYYY-MM [OUTDIR]}"
out="${2:-data}"
[[ "$month" =~ ^[0-9]{4}-[0-9]{2}$ ]] || { echo "month must be YYYY-MM" >&2; exit 2; }
start="${month}-01T00:00:00"
end="$(python3 -c "import datetime as d; y,m=map(int,'$month'.split('-')); print(d.date(y+m//12, m%12+1, 1).isoformat()+'T00:00:00')")"
mkdir -p "$out"
file="$out/sr_${month}.csv"; tmp="$(mktemp)"; trap 'rm -f "$tmp"' EXIT
: > "$file"
offset=0
while :; do
  curl -sS --fail --retry 3 --max-time 300 -G "https://data.cityofchicago.org/resource/v6vf-nfxy.csv" \
    --data-urlencode "\$select=sr_number,sr_type,sr_short_code,owner_department,status,origin,created_date,closed_date,duplicate,legacy_record,parent_sr_number,street_address,ward,latitude,longitude" \
    --data-urlencode "\$where=created_date >= '$start' AND created_date < '$end'" \
    --data-urlencode "\$order=sr_number" --data-urlencode "\$limit=50000" --data-urlencode "\$offset=$offset" > "$tmp"
  rows=$(( $(wc -l < "$tmp") - 1 ))
  if [ "$offset" -eq 0 ]; then cat "$tmp" >> "$file"; else tail -n +2 "$tmp" >> "$file"; fi
  [ "$rows" -lt 50000 ] && break
  offset=$((offset + 50000))
done
echo "$file: $(( $(wc -l < "$file") - 1 )) rows" >&2
