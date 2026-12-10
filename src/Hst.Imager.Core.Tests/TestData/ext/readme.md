# Ext test image files

This directory contains Ext2, Ext3 and Ext4 test image files created with the following commands:
```
fallocate --length 1mb ext2.img
mkfs.ext2 ./ext2.img
    
fallocate --length 3mb ext3.img
mkfs.ext3 ./ext3.img

fallocate --length 3mb ext4.img
mkfs.ext4 ./ext4.img    
```

Details can be shown for each image file with the command:
```
dumpe2fs -h ext2.img
```

## Resize test images

`ext-resize-test-images.zip` contains ext2, ext3 and ext4 test images used for testing moving and resizing ext partitions. Files are placed at the end of each file system, so shrinking relocates blocks and inodes:

- `resize-ext2.img`: 32 MB ext2 with 1 KB blocks.
- `resize-ext3.img`: 96 MB ext3 with 4 KB blocks and 16 MB block groups.
- `resize-ext4.img`: 128 MB ext4 with 4 KB blocks, 16 MB block groups, metadata_csum, 64bit, flex_bg and orphan_file.
- `resize-ext4-nocsum.img`: 64 MB ext4 with 2 KB blocks and 8 MB block groups with uninit_bg, without metadata_csum and 64bit.

The images are created with `create-resize-test-images.sh` in a Debian container, which has e2fsprogs:
```
docker run --rm -v "$PWD:/work" -w /work debian:bookworm-slim sh -c "sed 's/\r$//' create-resize-test-images.sh | sh"
```
