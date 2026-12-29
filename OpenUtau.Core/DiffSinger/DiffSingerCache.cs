using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using OpenUtau.Core.Render;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Serilog;

namespace OpenUtau.Core.DiffSinger {

    public class DiffSingerCache {
        private const string FormatHeader = "TENSORCACHE";
        private const int MaxTensorCount = 1024;

        private readonly ulong hash;
        private readonly string filename;

        public ulong Hash => hash;
        public string Filename => filename;

        public DiffSingerCache(ulong identifier, ICollection<NamedOnnxValue> inputs) {
            using var stream = new RenderHashStream();
            using (var writer = new BinaryWriter(stream)) {
                writer.Write(identifier);
                foreach (var onnxValue in inputs.OrderBy(v => v.Name, StringComparer.InvariantCulture)) {
                    SerializeNamedOnnxValue(writer, onnxValue);
                }
            }

            hash = stream.Digest();
            filename = $"ds-{hash:x16}.tensorcache";
        }

        public ICollection<NamedOnnxValue>? Load() {
            var cachePath = Path.Join(PathManager.Inst.CachePath, filename);
            if (!File.Exists(cachePath)) return null;

            try {
                using var stream = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var reader = new BinaryReader(stream);
                if (reader.ReadString() != FormatHeader) throw new InvalidDataException("Invalid tensor cache header.");
                var count = reader.ReadInt32();
                if (count is <= 0 or > MaxTensorCount) throw new InvalidDataException("Invalid tensor count.");
                var result = new List<NamedOnnxValue>(count);
                for (var i = 0; i < count; ++i) result.Add(DeserializeNamedOnnxValue(reader));
                if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected trailing tensor data.");
                return result;
            } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) {
                return null;
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or
                    ArgumentException or NotSupportedException or OverflowException or FormatException) {
                // 别删除刚被另一句替换的文件；下一次成功推理会发布完整结果。
                Log.Warning(e, "Ignoring invalid tensor cache {File}", filename);
                return null;
            }
        }

        public void Delete() {
            var cachePath = Path.Join(PathManager.Inst.CachePath, filename);
            if (File.Exists(cachePath)) {
                File.Delete(cachePath);
            }
        }

        public void Save(ICollection<NamedOnnxValue> outputs) {
            int count = outputs.Count;
            if (count is <= 0 or > MaxTensorCount) return;
            var cachePath = Path.Join(PathManager.Inst.CachePath, filename);
            // 不同乐句可能具有完全相同的编码器输入。关闭同目录临时文件后再原子替换。
            string temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool ownsTemp = false;
            try {
                Directory.CreateDirectory(PathManager.Inst.CachePath);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    ownsTemp = true;
                    using var writer = new BinaryWriter(stream);
                    writer.Write(FormatHeader);
                    writer.Write(count);
                    foreach (var value in outputs) SerializeNamedOnnxValue(writer, value);
                }
                File.Move(temp, cachePath, overwrite: true);
                ownsTemp = false;
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                // 缓存被清理、占用或不可写时，仍可使用已经推理出的结果。
                Log.Warning(e, "Could not save tensor cache {File}", filename);
            } finally {
                if (ownsTemp) {
                    try { File.Delete(temp); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                        Log.Debug(e, "Could not remove temporary tensor cache {File}", temp);
                    }
                }
            }
        }

        private static void SerializeNamedOnnxValue(BinaryWriter writer, NamedOnnxValue namedOnnxValue) {
            if (namedOnnxValue.ValueType != OnnxValueType.ONNX_TYPE_TENSOR) {
                throw new NotSupportedException(
                    $"[TensorCache] The only supported ONNX value type is {OnnxValueType.ONNX_TYPE_TENSOR}. Got {namedOnnxValue.ValueType} instead."
                    );
            }
            // name
            writer.Write(namedOnnxValue.Name);
            var tensorBase = (TensorBase) namedOnnxValue.Value;
            var elementType = tensorBase.GetTypeInfo().ElementType;
            // dtype
            writer.Write((int)elementType);
            switch (elementType) {
                case TensorElementType.Float: {
                    var tensor = namedOnnxValue.AsTensor<float>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.UInt8: {
                    var tensor = namedOnnxValue.AsTensor<byte>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.Int8: {
                    var tensor = namedOnnxValue.AsTensor<sbyte>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.UInt16: {
                    var tensor = namedOnnxValue.AsTensor<ushort>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.Int16: {
                    var tensor = namedOnnxValue.AsTensor<short>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.Int32: {
                    var tensor = namedOnnxValue.AsTensor<int>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.Int64: {
                    var tensor = namedOnnxValue.AsTensor<long>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.String: {
                    var tensor = namedOnnxValue.AsTensor<string>();
                    WriteShape(writer, tensor);
                    foreach (var element in tensor) writer.Write(element);
                    break;
                }
                case TensorElementType.Bool: {
                    var tensor = namedOnnxValue.AsTensor<bool>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.Float16: {
                    var tensor = namedOnnxValue.AsTensor<Float16>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.Double: {
                    var tensor = namedOnnxValue.AsTensor<double>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.UInt32: {
                    var tensor = namedOnnxValue.AsTensor<uint>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.UInt64: {
                    var tensor = namedOnnxValue.AsTensor<ulong>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.BFloat16: {
                    var tensor = namedOnnxValue.AsTensor<BFloat16>();
                    SerializeTensor(writer, tensor);
                    break;
                }
                case TensorElementType.Complex64:
                case TensorElementType.Complex128:
                case TensorElementType.DataTypeMax:
                default:
                    throw new NotSupportedException($"[TensorCache] Unsupported tensor element type: {elementType}.");
            }
        }

        private static void WriteShape<T>(BinaryWriter writer, Tensor<T> tensor) {
            if (tensor.IsReversedStride) {
                throw new NotSupportedException("[TensorCache] Tensors in reversed strides are not supported.");
            }
            // rank
            writer.Write(tensor.Rank);
            // shape
            foreach (var dim in tensor.Dimensions) {
                writer.Write(dim);
            }
            // size
            writer.Write(checked((int)tensor.Length));
        }

        /// <summary>连续张量直接写入缓存或缓存键，避免先复制为元素数组再复制为字节数组。</summary>
        private static void SerializeTensor<T>(BinaryWriter writer, Tensor<T> tensor) where T : unmanaged {
            WriteShape(writer, tensor);
            if (tensor is DenseTensor<T> dense) {
                writer.Write(MemoryMarshal.AsBytes(dense.Buffer.Span[..(int)tensor.Length]));
                return;
            }
            // 非连续张量也按原顺序写入，不为缓存键或文件额外展开整个张量。
            Span<T> chunk = stackalloc T[256];
            int used = 0;
            foreach (var element in tensor) {
                chunk[used++] = element;
                if (used == chunk.Length) {
                    writer.Write(MemoryMarshal.AsBytes(chunk));
                    used = 0;
                }
            }
            if (used > 0) writer.Write(MemoryMarshal.AsBytes(chunk[..used]));
        }

        private static NamedOnnxValue DeserializeNamedOnnxValue(BinaryReader reader) {
            // name
            var name = reader.ReadString();
            // dtype
            var dtype = (TensorElementType)reader.ReadInt32();
            // rank
            var rank = reader.ReadInt32();
            if (rank is < 0 or > 64) throw new InvalidDataException("Invalid tensor rank.");
            // 分配数据缓冲前核对形状与元素数；零阶张量恰有一个元素。
            int[] shape = new int[rank];
            int elements = 1;
            for (var i = 0; i < rank; ++i) {
                int dimension = reader.ReadInt32();
                if (dimension < 0) throw new InvalidDataException("Negative tensor dimension.");
                shape[i] = dimension;
                elements = checked(elements * dimension);
            }
            var size = reader.ReadInt32();
            if (size != elements || size > Array.MaxLength || size > reader.BaseStream.Length - reader.BaseStream.Position) {
                throw new InvalidDataException("Invalid tensor length.");
            }
            NamedOnnxValue namedOnnxValue;
            switch (dtype) {
                case TensorElementType.Float: {
                    var tensor = DeserializeTensor<float>(reader, size, sizeof(float), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.UInt8: {
                    var tensor = DeserializeTensor<byte>(reader, size, sizeof(byte), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.Int8: {
                    var tensor = DeserializeTensor<sbyte>(reader, size, sizeof(sbyte), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.UInt16: {
                    var tensor = DeserializeTensor<ushort>(reader, size, sizeof(ushort), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.Int16: {
                    var tensor = DeserializeTensor<short>(reader, size, sizeof(short), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.Int32: {
                    var tensor = DeserializeTensor<int>(reader, size, sizeof(int), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.Int64: {
                    var tensor = DeserializeTensor<long>(reader, size, sizeof(long), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.String: {
                    var data = new string[size];
                    for (var i = 0; i < size; ++i) {
                        data[i] = reader.ReadString();
                    }
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, new DenseTensor<string>(data, shape));
                    break;
                }
                case TensorElementType.Bool: {
                    var tensor = DeserializeTensor<bool>(reader, size, sizeof(bool), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.Float16: {
                    var tensor = DeserializeTensor<Float16>(reader, size, sizeof(ushort), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.Double: {
                    var tensor = DeserializeTensor<double>(reader, size, sizeof(double), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.UInt32: {
                    var tensor = DeserializeTensor<uint>(reader, size, sizeof(uint), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.UInt64: {
                    var tensor = DeserializeTensor<ulong>(reader, size, sizeof(ulong), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.BFloat16: {
                    var tensor = DeserializeTensor<BFloat16>(reader, size, sizeof(ushort), shape);
                    namedOnnxValue = NamedOnnxValue.CreateFromTensor(name, tensor);
                    break;
                }
                case TensorElementType.Complex64:
                case TensorElementType.Complex128:
                case TensorElementType.DataTypeMax:
                default:
                    throw new NotSupportedException($"[TensorCache] Unsupported tensor element type: {dtype}.");
            }

            return namedOnnxValue;
        }

        private static Tensor<T> DeserializeTensor<T>(BinaryReader reader, int size, int typeSize, ReadOnlySpan<int> shape) where T : unmanaged {
            // AsBytes 的长度为 int。先检查字节数，再分配最终数组；短读不会发布未填充的数据。
            if (checked(size * typeSize) > reader.BaseStream.Length - reader.BaseStream.Position) {
                throw new InvalidDataException("Tensor cache is truncated.");
            }
            var data = GC.AllocateUninitializedArray<T>(size);
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
            return new DenseTensor<T>(data, shape);
        }
    }
}
