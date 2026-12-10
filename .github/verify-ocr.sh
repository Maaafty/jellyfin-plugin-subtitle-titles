#!/bin/bash
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
apt-get -qq update
apt-get -yqq install --no-install-recommends python3 python3-pil fonts-noto-cjk >/dev/null
python3 - <<'PY'
from PIL import Image, ImageDraw, ImageFont

font_sc = ImageFont.truetype("/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc", 36, index=2)
font_tc = ImageFont.truetype("/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc", 36, index=3)
font_jp = ImageFont.truetype("/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc", 36, index=0)

cases = [
    ("sc_en", font_sc, "我们必须立刻离开这里，不要回头！", font_sc, "We must leave here immediately, do not look back!"),
    ("tc_en", font_tc, "這是一個關於時間與記憶的奇蹟故事", font_tc, "This is a miracle story about time and memory"),
    ("sc_jp", font_sc, "今天的晚霞真美啊，明天也会放晴吧", font_jp, "今日の夕焼けは綺麗だね、明日も晴れるかな"),
    ("tc_jp", font_tc, "歡迎來到這個充滿夢想與希望的世界", font_jp, "夢と希望に満ちたこの世界へようこそ"),
]

for name, f1, l1, f2, l2 in cases:
    img = Image.new("L", (960, 128), 255)
    d = ImageDraw.Draw(img)
    d.text((24, 16), l1, fill=0, font=f1)
    d.text((24, 70), l2, fill=0, font=f2)
    img.save(f"/tmp/{name}.pgm")
PY

export LD_LIBRARY_PATH="/rt/lib"
for name in sc_en tc_en sc_jp tc_jp; do
    echo "=== OCR VERIFY: $name ==="
    out=$(/rt/bin/bitmap-ocr --image "/tmp/${name}.pgm" /rt/ppocrv5)
    echo "$out"
    lines=$(printf "%s\n" "$out" | grep -c . || true)
    test "$lines" -ge 2
done
