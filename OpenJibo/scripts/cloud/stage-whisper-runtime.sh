#!/bin/sh
set -eu

source_dir=$1
runtime_dir=$2
model=$3

mkdir -p "$runtime_dir/build/bin" "$runtime_dir/models"
cp -a "$source_dir/build/bin/whisper-cli" "$source_dir/build/bin/whisper-server" \
  "$source_dir"/build/bin/libwhisper.so* "$source_dir"/build/bin/libggml*.so* \
  "$runtime_dir/build/bin/"
cp "$source_dir/build/CMakeCache.txt" "$runtime_dir/build/"
cp "$source_dir/models/ggml-$model.bin" "$runtime_dir/models/"
if [ "$model" = base.en ]; then
  cp "$source_dir/models/OPENAI-WHISPER-LICENSE.txt" "$runtime_dir/models/"
fi
cp "$source_dir/LICENSE" "$source_dir/openjibo-source-commit.txt" \
  "$source_dir/openjibo-source.tar.gz" "$source_dir/openjibo-source-sha256.txt" \
  "$runtime_dir/"
