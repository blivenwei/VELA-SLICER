// draco 1.5.7 的 draco_features.h（上游由 CMake 生成，DEP-020）：照 Lix / Orca deps 构建所用的 CMake 缺省选项手写（D-DRC-001 第 1 节第 7 条）。
// 宏集与上游 cmake/draco_options.cmake 的 draco_set_optional_features 在缺省选项下的结果相同：网格与点云压缩、法向编码、标准与预测 edgebreaker、
// 向后兼容、属性下标与值去重；不开转码器、glTF 位流限定、Unity / Maya 插件。
#ifndef DRACO_FEATURES_H_
#define DRACO_FEATURES_H_
#define DRACO_POINT_CLOUD_COMPRESSION_SUPPORTED
#define DRACO_MESH_COMPRESSION_SUPPORTED
#define DRACO_NORMAL_ENCODING_SUPPORTED
#define DRACO_STANDARD_EDGEBREAKER_SUPPORTED
#define DRACO_PREDICTIVE_EDGEBREAKER_SUPPORTED
#define DRACO_BACKWARDS_COMPATIBILITY_SUPPORTED
#define DRACO_ATTRIBUTE_INDICES_DEDUPLICATION_SUPPORTED
#define DRACO_ATTRIBUTE_VALUES_DEDUPLICATION_SUPPORTED
#endif  // DRACO_FEATURES_H_
