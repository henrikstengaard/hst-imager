#!/bin/sh
# Creates ext2, ext3 and ext4 test images with files placed at end of file system for testing moving and resizing
# ext partitions. Files are written with debugfs after filler blocks and inodes are allocated, which are deleted
# afterwards, so shrinking file systems must relocate blocks and inodes. Directories are indexed with e2fsck -D.
#
# Run from this directory with:
# docker run --rm -v "$PWD:/work" -w /work debian:bookworm-slim sh create-resize-test-images.sh
set -e

src=/tmp/src
rm -rf "$src"
mkdir -p "$src"

# create file with 512 byte chunks unique to file id and chunk number, so every block in file has different data
make_file() {
    awk -v size="$2" -v id="$3" 'BEGIN { pad = sprintf("%481s", ""); gsub(/ /, "x", pad); for (i = 0; i * 512 < size; i++) printf "%-30s%s\n", id ":" i, pad }' | head -c "$2" > "$1"
}

make_file "$src/small.txt" 100 small
make_file "$src/block.bin" 4096 block
make_file "$src/medium.bin" 70000 medium
make_file "$src/large.bin" 1572864 large
make_file "$src/big.bin" 3145728 big
make_file "$src/fragmented.bin" 307200 fragmented
make_file "$src/frag.bin" 8192 frag
make_file "$src/eavalue" 600 eavalue
: > "$src/empty"

# create image with type, size, mkfs options, filler size in kb, number of filler inodes and tune2fs options
# applied after filler blocks and inodes are allocated
create_image() {
    name=$1
    size=$2
    options=$3
    filler_kb=$4
    filler_inodes=$5
    tune_options=$6
    image="$name.img"
    script=/tmp/debugfs.txt

    rm -f "$image"
    truncate -s "$size" "$image"
    # shellcheck disable=SC2086
    mke2fs -q -F $options -L "${name#resize-}" "$image"

    # filler isn't zeros, as debugfs writes zero blocks as holes
    tr "\\000" "f" < /dev/zero | head -c $((filler_kb * 1024)) > /tmp/filler

    # allocate filler blocks and inodes, so files are written at end of file system
    {
        echo "write /tmp/filler filler"
        echo "mkdir fill"
        i=0
        while [ $i -lt "$filler_inodes" ]; do
            echo "write $src/empty fill/f$i"
            i=$((i + 1))
        done
    } > "$script"
    debugfs -w -f "$script" "$image" > /dev/null 2>&1

    if [ -n "$tune_options" ]; then
        # shellcheck disable=SC2086
        tune2fs $tune_options "$image" > /dev/null
    fi

    # write files, fragmented files, hard link, symlinks, extended attributes and a large directory
    {
        echo "mkdir data"
        echo "mkdir data/sub"
        echo "mkdir data/sub/deep"
        echo "mkdir data/large-dir"
        echo "mkdir frag"
        echo "write $src/empty data/empty.txt"
        echo "write $src/small.txt data/small.txt"
        echo "write $src/block.bin data/block.bin"
        echo "write $src/medium.bin data/medium.bin"
        echo "write $src/large.bin data/sub/large.bin"
        echo "write $src/big.bin data/sub/deep/big.bin"
        i=0
        while [ $i -lt 40 ]; do
            echo "write $src/frag.bin frag/a$i"
            i=$((i + 1))
        done
        i=0
        while [ $i -lt 40 ]; do
            echo "rm frag/a$i"
            i=$((i + 2))
        done
        echo "write $src/fragmented.bin data/fragmented.bin"
        echo "ln data/medium.bin data/sub/hard-link.bin"
        echo "sif data/medium.bin links_count 2"
        echo "symlink data/fast-link small.txt"
        echo "symlink data/slow-link sub/deep/../../sub/deep/../../sub/deep/../../sub/deep/../../sub/deep/big.bin"
        echo "ea_set data/small.txt user.small small-value"
        echo "ea_set -f $src/eavalue data/medium.bin user.large"
        i=0
        while [ $i -lt 300 ]; do
            echo "write $src/small.txt data/large-dir/file-with-a-long-name-$i.txt"
            i=$((i + 1))
        done
    } > "$script"
    debugfs -w -f "$script" "$image" > /dev/null 2>&1

    # delete filler blocks and inodes
    {
        echo "rm filler"
        i=0
        while [ $i -lt "$filler_inodes" ]; do
            echo "rm fill/f$i"
            i=$((i + 1))
        done
        echo "rmdir fill"
    } > "$script"
    debugfs -w -f "$script" "$image" > /dev/null 2>&1

    # index directories and check file system
    e2fsck -fyD "$image" > /dev/null 2>&1 || true
    e2fsck -fn "$image"
    dumpe2fs "$image" > "$name.txt" 2> /dev/null
}

create_image resize-ext2 32M "-t ext2 -b 1024 -N 1024" 18000 600
create_image resize-ext3 96M "-t ext3 -b 4096 -g 4096 -N 1536" 51200 900
create_image resize-ext4 128M "-t ext4 -b 4096 -g 4096 -N 2048" 71680 1200 "-O orphan_file"
create_image resize-ext4-nocsum 64M "-t ext4 -b 2048 -g 4096 -N 2048 -O ^metadata_csum,^64bit,uninit_bg" 35840 1200

rm -f ext-resize-test-images.zip
apt-get update > /dev/null 2>&1 && apt-get install -y zip > /dev/null 2>&1
zip -9 ext-resize-test-images.zip resize-ext2.img resize-ext3.img resize-ext4.img resize-ext4-nocsum.img
rm -f resize-ext2.img resize-ext3.img resize-ext4.img resize-ext4-nocsum.img
