using System;
using System.Collections.Generic;
using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.PixelFormats;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Rampastring.Tools;

namespace DTAClient.DXGUI.Expand
{
    /// <summary>
    /// GIF动画渲染控件 - 支持加载和播放GIF动画
    /// </summary>
    public class GifRenderer : IDisposable
    {
        private List<Texture2D> _frames = new List<Texture2D>(); // 存储所有帧纹理
        private List<float> _frameDelays = new List<float>(); // 存储每帧的延迟时间（秒）
        private GraphicsDevice _graphicsDevice; // 图形设备引用
        private double _currentTime; // 当前帧已显示时间
        private int _currentFrameIndex; // 当前帧索引
        private bool _isPlaying = true; // 播放状态
        private bool _isDisposed = false; // 释放标记

        /// <summary>
        /// 获取或设置是否循环播放
        /// </summary>
        public bool IsLooping { get; set; } = true;

        /// <summary>
        /// 获取GIF帧数
        /// </summary>
        public int FrameCount => _frames.Count;

        /// <summary>
        /// 获取或设置播放状态
        /// </summary>
        public bool IsPlaying
        {
            get => _isPlaying;
            set => _isPlaying = value;
        }

        /// <summary>
        /// 初始化GIF渲染器
        /// </summary>
        /// <param name="graphicsDevice">图形设备</param>
        public GifRenderer(GraphicsDevice graphicsDevice)
        {
            _graphicsDevice = graphicsDevice ?? throw new ArgumentNullException(nameof(graphicsDevice));
        }

        /// <summary>
        /// 从文件加载GIF动画
        /// </summary>
        /// <param name="filePath">GIF文件路径</param>
        public void LoadGif(string filePath)
        {
            if (_isDisposed)
                throw new ObjectDisposedException(nameof(GifRenderer));

            if (string.IsNullOrEmpty(filePath))
                throw new ArgumentNullException(nameof(filePath));

            if (!File.Exists(filePath))
            {
                Logger.Log($"GifRenderer: GIF文件不存在 - {filePath}");
                return;
            }

            try
            {
                // 清除现有帧
                ClearFrames();

                // 使用ImageSharp加载GIF
                using (var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read))
                {
                    var image = Image.Load<Rgba32>(fileStream, new GifDecoder());
                    
                    // 处理GIF帧
                    for (int i = 0; i < image.Frames.Count; i++)
                    {
                        var frame = image.Frames[i];
                        
                        // 获取帧延迟（GIF延迟单位是1/100秒）
                        var gifMetadata = frame.Metadata.GetGifMetadata();
                        float delay = gifMetadata.FrameDelay > 0 ? gifMetadata.FrameDelay / 100.0f : 0.1f; // 默认0.1秒
                        
                        // 创建纹理
                        Texture2D texture = CreateTextureFromFrame(frame);
                        
                        _frames.Add(texture);
                        _frameDelays.Add(delay);
                    }

                    Logger.Log($"GifRenderer: 成功加载GIF - {Path.GetFileName(filePath)}, 帧数: {_frames.Count}");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"GifRenderer: 加载GIF失败 {filePath} - {ex.Message}");
                ClearFrames();
                throw;
            }
        }

        /// <summary>
        /// 从ImageSharp帧创建XNA纹理
        /// </summary>
        private Texture2D CreateTextureFromFrame(ImageFrame<Rgba32> frame)
        {
            // 创建纹理
            var texture = new Texture2D(_graphicsDevice, frame.Width, frame.Height);
            
            // 将像素数据复制到纹理 - 使用Microsoft.Xna.Framework.Color
            var pixelData = new Microsoft.Xna.Framework.Color[frame.Width * frame.Height];
            for (int y = 0; y < frame.Height; y++)
            {
                for (int x = 0; x < frame.Width; x++)
                {
                    var pixel = frame[x, y];
                    pixelData[y * frame.Width + x] = new Microsoft.Xna.Framework.Color(pixel.R, pixel.G, pixel.B, pixel.A);
                }
            }
            
            texture.SetData(pixelData);
            return texture;
        }

        /// <summary>
        /// 更新GIF动画状态
        /// </summary>
        /// <param name="gameTime">游戏时间</param>
        public void Update(GameTime gameTime)
        {
            if (_isDisposed || !_isPlaying || _frames.Count == 0)
                return;

            // 累加时间
            _currentTime += gameTime.ElapsedGameTime.TotalSeconds;

            // 检查是否需要切换到下一帧
            if (_currentTime >= _frameDelays[_currentFrameIndex])
            {
                _currentTime -= _frameDelays[_currentFrameIndex];
                _currentFrameIndex++;

                // 循环处理
                if (_currentFrameIndex >= _frames.Count)
                {
                    _currentFrameIndex = IsLooping ? 0 : _frames.Count - 1;
                    if (!IsLooping)
                        _isPlaying = false; // 非循环模式播放完成后停止
                }
            }
        }

        /// <summary>
        /// 绘制当前帧
        /// </summary>
        /// <param name="spriteBatch">精灵批处理</param>
        /// <param name="position">绘制位置</param>
        /// <param name="scale">缩放比例</param>
        public void Draw(SpriteBatch spriteBatch, Vector2 position, float scale = 1.0f)
        {
            if (_isDisposed || _frames.Count == 0 || _currentFrameIndex >= _frames.Count)
                return;

            var texture = _frames[_currentFrameIndex];
            // 明确使用Microsoft.Xna.Framework.Rectangle
            var sourceRect = new Microsoft.Xna.Framework.Rectangle(0, 0, texture.Width, texture.Height);
            var destRect = new Microsoft.Xna.Framework.Rectangle(
                (int)position.X, 
                (int)position.Y, 
                (int)(texture.Width * scale), 
                (int)(texture.Height * scale)
            );

            spriteBatch.Draw(texture, destRect, sourceRect, Microsoft.Xna.Framework.Color.White);
        }

        /// <summary>
        /// 开始播放
        /// </summary>
        public void Play()
        {
            _isPlaying = true;
        }

        /// <summary>
        /// 暂停播放
        /// </summary>
        public void Pause()
        {
            _isPlaying = false;
        }

        /// <summary>
        /// 停止播放并重置到第一帧
        /// </summary>
        public void Stop()
        {
            _isPlaying = false;
            _currentFrameIndex = 0;
            _currentTime = 0;
        }

        /// <summary>
        /// 清除所有帧数据
        /// </summary>
        private void ClearFrames()
        {
            foreach (var texture in _frames)
            {
                texture?.Dispose();
            }
            _frames.Clear();
            _frameDelays.Clear();
            _currentFrameIndex = 0;
            _currentTime = 0;
        }

        /// <summary>
        /// 释放资源
        /// </summary>
        public void Dispose()
        {
            if (!_isDisposed)
            {
                ClearFrames();
                _isDisposed = true;
            }
        }
    }
}