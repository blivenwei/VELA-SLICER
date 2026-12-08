/* 编译 mcut 源码时强制包含（-include）：把 mcut 写到 stdout 的 printf 改写到 stderr。
 * 原版 mcut 每次 dispatch 往 stdout 打版权提示（kernel.cpp lmsg），个别路径另打诊断行；
 * SliceCore 的 Worker 用 stdout 传协议 JSON，混入即坏帧。只改输出流，不改 vendor 源码（SHA256SUMS 照旧）。 */
#ifndef SNMCUT_STDIO_H
#define SNMCUT_STDIO_H
#include <stdio.h>
#ifdef __cplusplus
#include <cstdio>
#endif
#define printf(...) fprintf(stderr, __VA_ARGS__)
#endif
