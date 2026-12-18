#!/bin/sh
# $@ = the command that runs the probe. One process per case, because some cases kill it.
# Prints one row per (kind, destination, source): the answer at each length.
one() {
  out=$("$@" 2>&1 | sed -n 1p)
  case "$out" in
    NRE) printf ' NRE  ' ;;
    ok) printf ' ok   ' ;;
    Fatal*) printf ' FATAL' ;;
    *) printf ' ?(%s)' "$out" ;;
  esac
}
"$@" header
row() {
  kind=$1; dst=$2; src=$3; shift 3
  printf '%-9s dst=%-8s src=%-8s' "$kind" "$dst" "$src"
  for n in $LENGTHS; do one "$@" "$kind" "$dst" "$src" "$n"; done
  echo
}
LENGTHS="1 8 16 17 64 65 256 1024 2048 2049 4096 65536"
echo "lengths:                              $LENGTHS"
for kind in variable unaligned; do
  row $kind valid null "$@"
  row $kind null valid "$@"
  row $kind null null "$@"
  row $kind unmapped null "$@"
  row $kind null unmapped "$@"
  row $kind null edge1 "$@"
  row $kind null edge8 "$@"
  row $kind null edge16 "$@"
  row $kind null edge64 "$@"
  row $kind edge1 null "$@"
done
LENGTHS="1 8 16 32 64 128 256 4096"
echo "constant lengths:                     $LENGTHS"
row constant valid null "$@"
row constant null valid "$@"
row constant null null "$@"
row constant unmapped null "$@"
row constant null unmapped "$@"
row constant null edge1 "$@"
row constant null edge8 "$@"
row constant null edge16 "$@"
row constant edge1 null "$@"
