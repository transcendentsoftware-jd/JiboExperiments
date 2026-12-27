using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Infrastructure.Audio;
using Jibo.Cloud.Infrastructure.Platform;
using Jibo.Runtime.Abstractions;

namespace Jibo.Cloud.Tests.WebSockets;

public sealed class LocalWhisperCppBufferedAudioSttStrategyTests
{
    [Fact]
    public void CanHandle_ReturnsFalse_WhenLocalWhisperIsDisabled()
    {
        var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = false,
                FfmpegPath = "ffmpeg",
                WhisperCliPath = "whisper-cli",
                WhisperModelPath = "model.bin"
            },
            new FakeExternalProcessRunner());

        var turn = new TurnContext
        {
            Attributes = new Dictionary<string, object?>
            {
                ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage(), BuildAudioBearingPage() }
            }
        };

        Assert.False(strategy.CanHandle(turn));
    }

    [Fact]
    public void CanHandle_ReturnsFalse_WhenConfiguredAbsoluteWhisperPathIsMissing()
    {
        var previousCli = Environment.GetEnvironmentVariable("OPENJIBO_STT_WHISPER_CLI_PATH");
        var previousCliAlias = Environment.GetEnvironmentVariable("WHISPER_CLI_PATH");
        var previousModel = Environment.GetEnvironmentVariable("OPENJIBO_STT_WHISPER_MODEL_PATH");
        var previousModelAlias = Environment.GetEnvironmentVariable("WHISPER_MODEL_PATH");
        try
        {
            Environment.SetEnvironmentVariable("OPENJIBO_STT_WHISPER_CLI_PATH", null);
            Environment.SetEnvironmentVariable("WHISPER_CLI_PATH", null);
            Environment.SetEnvironmentVariable("OPENJIBO_STT_WHISPER_MODEL_PATH", null);
            Environment.SetEnvironmentVariable("WHISPER_MODEL_PATH", null);

            var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "/usr/bin/ffmpeg",
                    WhisperCliPath = "/path/that/does/not/exist/whisper-cli",
                    WhisperModelPath = "/path/that/does/not/exist/model.bin"
                },
                new FakeExternalProcessRunner());

            var turn = new TurnContext
            {
                Attributes = new Dictionary<string, object?>
                {
                    ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage(), BuildAudioBearingPage() }
                }
            };

            Assert.False(strategy.CanHandle(turn));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENJIBO_STT_WHISPER_CLI_PATH", previousCli);
            Environment.SetEnvironmentVariable("WHISPER_CLI_PATH", previousCliAlias);
            Environment.SetEnvironmentVariable("OPENJIBO_STT_WHISPER_MODEL_PATH", previousModel);
            Environment.SetEnvironmentVariable("WHISPER_MODEL_PATH", previousModelAlias);
        }
    }

    [Fact]
    public void CanHandle_ReturnsFalse_WhenBufferedAudioHasNoOpusIdentificationHeader()
    {
        var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "ffmpeg",
                WhisperCliPath = "whisper-cli",
                WhisperModelPath = "model.bin"
            },
            new FakeExternalProcessRunner());

        var turn = new TurnContext
        {
            Attributes = new Dictionary<string, object?>
            {
                ["bufferedAudioFrames"] = new[] { BuildMinimalOggPageWithoutOpusHead() }
            }
        };

        Assert.False(strategy.CanHandle(turn));
    }

    [Fact]
    public void CanHandle_ReturnsFalse_WhenBufferedAudioHasOnlyMetadataPages()
    {
        var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "ffmpeg",
                WhisperCliPath = "whisper-cli",
                WhisperModelPath = "model.bin"
            },
            new FakeExternalProcessRunner());

        var turn = new TurnContext
        {
            Attributes = new Dictionary<string, object?>
            {
                ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage() }
            }
        };

        Assert.False(strategy.CanHandle(turn));
    }

    [Fact]
    public void CanHandle_ReturnsFalse_WhenBufferedAudioIsBelowNoiseFloor()
    {
        var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "ffmpeg",
                WhisperCliPath = "whisper-cli",
                WhisperModelPath = "model.bin"
            },
            new FakeExternalProcessRunner());

        var turn = new TurnContext
        {
            Attributes = new Dictionary<string, object?>
            {
                ["bufferedAudioBytes"] = 47,
                ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage(), BuildAudioBearingPage() }
            }
        };

        Assert.False(strategy.CanHandle(turn));
    }

    [Fact]
    public void Resolve_UsesEnvironmentOverrides_WhenConfiguredPathsAreEmpty()
    {
        var resolved = BufferedAudioSttPathResolver.Resolve(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "",
                WhisperCliPath = "",
                WhisperModelPath = ""
            },
            name => name switch
            {
                "OPENJIBO_STT_FFMPEG_PATH" => "/custom/bin/ffmpeg",
                "OPENJIBO_STT_WHISPER_CLI_PATH" => "/custom/bin/whisper-cli",
                "OPENJIBO_STT_WHISPER_MODEL_PATH" => "/custom/models/ggml-base.en.bin",
                _ => null
            },
            path => path.StartsWith("/custom/", StringComparison.Ordinal),
            null,
            OperatingSystemPlatform.MacOS
        );

        Assert.Equal("/custom/bin/ffmpeg", resolved.FfmpegPath);
        Assert.Equal("/custom/bin/whisper-cli", resolved.WhisperCliPath);
        Assert.Equal("/custom/models/ggml-base.en.bin", resolved.WhisperModelPath);
    }

    [Fact]
    public void Resolve_EnablesWhisperServer_WhenLocalWhisperCppAndAutoStartAreOn()
    {
        var resolved = BufferedAudioSttPathResolver.Resolve(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                EnableWhisperServer = false,
                AutoStartWhisperServer = true,
                FfmpegPath = "ffmpeg",
                WhisperCliPath = "/custom/bin/whisper-cli",
                WhisperModelPath = "/custom/models/ggml-base.en.bin"
            },
            _ => null,
            path => path.StartsWith("/custom/", StringComparison.Ordinal),
            null,
            OperatingSystemPlatform.Linux);

        Assert.True(resolved.EnableWhisperServer);
        Assert.True(resolved.AutoStartWhisperServer);
        Assert.Equal("http://127.0.0.1:8090", resolved.WhisperServerUrl);
    }

    [Fact]
    public void Resolve_DiscoversWhisperServerBesideWhisperCli()
    {
        var existingPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "/opt/homebrew/bin/whisper-cli",
            "/opt/homebrew/bin/whisper-server",
            "/opt/homebrew/share/whisper-cpp/models/ggml-base.en.bin"
        };

        var resolved = BufferedAudioSttPathResolver.Resolve(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "ffmpeg",
                WhisperCliPath = "/opt/homebrew/bin/whisper-cli",
                WhisperModelPath = "/opt/homebrew/share/whisper-cpp/models/ggml-base.en.bin",
                WhisperServerBinPath = null
            },
            _ => null,
            existingPaths.Contains,
            null,
            OperatingSystemPlatform.MacOS);

        Assert.Equal("/opt/homebrew/bin/whisper-server", resolved.WhisperServerBinPath);
    }

    [Fact]
    public void Resolve_RespectsExplicitWhisperServerDisableEnv()
    {
        var resolved = BufferedAudioSttPathResolver.Resolve(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                EnableWhisperServer = true,
                AutoStartWhisperServer = true,
                FfmpegPath = "ffmpeg",
                WhisperCliPath = "whisper-cli",
                WhisperModelPath = "models/ggml-base.en.bin"
            },
            name => name == "OPENJIBO_STT_ENABLE_WHISPER_SERVER" ? "false" : null,
            _ => true,
            null,
            OperatingSystemPlatform.Linux);

        Assert.False(resolved.EnableWhisperServer);
    }

    [Fact]
    public void TryParseLoopbackEndpoint_AcceptsLoopbackHttpUrls()
    {
        Assert.True(WhisperServerHostedService.TryParseLoopbackEndpoint(
            "http://127.0.0.1:8090", out var host, out var port));
        Assert.Equal("127.0.0.1", host);
        Assert.Equal(8090, port);

        Assert.True(WhisperServerHostedService.TryParseLoopbackEndpoint(
            "http://localhost:8090/", out host, out port));
        Assert.Equal("localhost", host);
        Assert.Equal(8090, port);
    }

    [Fact]
    public void TryParseLoopbackEndpoint_RejectsRemoteUrls()
    {
        Assert.False(WhisperServerHostedService.TryParseLoopbackEndpoint(
            "http://whisper.example:8090", out _, out _));
    }

    [Fact]
    public void Resolve_UsesMacDiscovery_WhenLegacyLinuxDefaultsAreConfigured()
    {
        const string homeDirectory = "/Users/test";
        var existingPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "/opt/homebrew/bin/ffmpeg",
            "/opt/homebrew/bin/whisper-cli",
            Path.Combine(homeDirectory, "whisper.cpp", "models", "ggml-base.en.bin")
        };

        var resolved = BufferedAudioSttPathResolver.Resolve(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "/usr/bin/ffmpeg",
                WhisperCliPath = "/usr/bin/whisper.cpp/build/bin/whisper-cli",
                WhisperModelPath = "/usr/bin/whisper.cpp/models/ggml-base.en.bin"
            },
            _ => null,
            existingPaths.Contains,
            homeDirectory,
            OperatingSystemPlatform.MacOS);

        Assert.Equal("/opt/homebrew/bin/ffmpeg", resolved.FfmpegPath);
        Assert.Equal("/opt/homebrew/bin/whisper-cli", resolved.WhisperCliPath);
        Assert.Equal(Path.Combine(homeDirectory, "whisper.cpp", "models", "ggml-base.en.bin"),
            resolved.WhisperModelPath);
    }

    [Fact]
    public void Resolve_KeepsExplicitRelativePaths()
    {
        var resolved = BufferedAudioSttPathResolver.Resolve(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "ffmpeg",
                WhisperCliPath = "whisper-cli",
                WhisperModelPath = "models/ggml-base.en.bin"
            },
            name => name switch
            {
                "OPENJIBO_STT_FFMPEG_PATH" => "/custom/bin/ffmpeg",
                "OPENJIBO_STT_WHISPER_CLI_PATH" => "/custom/bin/whisper-cli",
                "OPENJIBO_STT_WHISPER_MODEL_PATH" => "/custom/models/ggml-base.en.bin",
                _ => null
            },
            _ => true,
            "/Users/test",
            OperatingSystemPlatform.MacOS
        );

        Assert.Equal("ffmpeg", resolved.FfmpegPath);
        Assert.Equal("whisper-cli", resolved.WhisperCliPath);
        Assert.Equal("models/ggml-base.en.bin", resolved.WhisperModelPath);
    }

    [Fact]
    public void Resolve_ExpandsTildeConfiguredPaths_UsingHomeDirectory()
    {
        const string homeDirectory = "/Users/test";

        var resolved = BufferedAudioSttPathResolver.Resolve(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "~/bin/ffmpeg",
                WhisperCliPath = "~/whisper.cpp/build/bin/whisper-cli",
                WhisperModelPath = "~/whisper.cpp/models/ggml-base.en.bin"
            },
            _ => null,
            path => path is "/Users/test/bin/ffmpeg"
                or "/Users/test/whisper.cpp/build/bin/whisper-cli"
                or "/Users/test/whisper.cpp/models/ggml-base.en.bin",
            homeDirectory,
            OperatingSystemPlatform.MacOS);

        Assert.Equal("/Users/test/bin/ffmpeg", resolved.FfmpegPath);
        Assert.Equal("/Users/test/whisper.cpp/build/bin/whisper-cli", resolved.WhisperCliPath);
        Assert.Equal("/Users/test/whisper.cpp/models/ggml-base.en.bin", resolved.WhisperModelPath);
    }

    [Theory]
    [InlineData("shared/yes_no")]
    [InlineData("word-of-the-day/surprise")]
    public void CanHandle_ReturnsTrue_WhenShortAnswerTurnsStayUnderTheStandardNoiseFloor(string listenRule)
    {
        var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "ffmpeg",
                WhisperCliPath = "whisper-cli",
                WhisperModelPath = "model.bin"
            },
            new FakeExternalProcessRunner());

        var turn = new TurnContext
        {
            Attributes = new Dictionary<string, object?>
            {
                ["bufferedAudioBytes"] = 47,
                ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage(), BuildAudioBearingPage() },
                ["listenRules"] = new[] { listenRule }
            }
        };

        Assert.True(strategy.CanHandle(turn));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, false)]
    [InlineData(false, true, 3)]
    [InlineData(true, false, 3)]
    public async Task TranscribeAsync_UsesFfmpegAndWhisperCpp_WhenConfigured(
        bool widerSearch, bool applyAudioPreprocessing = true, int gainDb = 8)
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"openjibo-stt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var runner = new FakeExternalProcessRunner();
            var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "ffmpeg",
                    WhisperCliPath = "whisper-cli",
                    WhisperModelPath = "model.bin",
                    WhisperInputGainDb = gainDb,
                    TempDirectory = tempDirectory
                },
                runner);

            var turn = new TurnContext
            {
                TurnId = "turn-local-stt",
                Locale = "en-US",
                Attributes = new Dictionary<string, object?>
                {
                    ["bufferedAudioBytes"] = 147,
                    ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage() }
                }
            };

            var result = Assert.IsType<SttResult>(widerSearch
                ? await ((IBufferedAudioSttRetry)strategy).TranscribeWithWiderSearchAsync(turn, default, applyAudioPreprocessing)
                : await strategy.TranscribeAsync(turn));

            Assert.Equal("tell me a joke", result.Text);
            Assert.Equal("local-whispercpp-buffered-audio", result.Provider);
            Assert.Equal(2, runner.Calls.Count);
            Assert.Equal("ffmpeg", runner.Calls[0].FileName);
            Assert.Contains("-af", runner.Calls[0].Arguments);
            var filter = applyAudioPreprocessing
                ? $"silenceremove=start_periods=1:start_duration=0.03:start_threshold=-45dB:stop_periods=-1:stop_duration=0.5:stop_threshold=-45dB,volume={gainDb}dB"
                : "anull";
            Assert.Contains(filter, runner.Calls[0].Arguments);
            Assert.Equal("whisper-cli", runner.Calls[1].FileName);
            Assert.Contains("-m", runner.Calls[1].Arguments);
            Assert.Contains("model.bin", runner.Calls[1].Arguments);
            Assert.Contains("-f", runner.Calls[1].Arguments);
            Assert.Contains("--audio-ctx", runner.Calls[1].Arguments);
            Assert.Contains("512", runner.Calls[1].Arguments);
            Assert.Contains("-bs", runner.Calls[1].Arguments);
            var whisperArguments = runner.Calls[1].Arguments.ToArray();
            Assert.Equal(widerSearch ? "4" : "1", whisperArguments[Array.IndexOf(whisperArguments, "-bs") + 1]);
            Assert.Contains("-nt", runner.Calls[1].Arguments);
            Assert.Contains("-t", runner.Calls[1].Arguments);
            if (widerSearch) Assert.Empty(Directory.EnumerateFiles(tempDirectory));
            Assert.Equal(147, result.Metadata["bufferedAudioBytes"]);
            Assert.Equal(filter, result.Metadata["ffmpegAudioFilter"]);
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task TranscribeAsync_FallsBackToHint_WhenWhisperReturnsNoTranscript()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"openjibo-stt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var runner = new FakeExternalProcessRunner(string.Empty);
            var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "ffmpeg",
                    WhisperCliPath = "whisper-cli",
                    WhisperModelPath = "model.bin",
                    TempDirectory = tempDirectory
                },
                runner);

            var turn = new TurnContext
            {
                TurnId = "turn-local-stt-hint-fallback",
                Locale = "en-US",
                Attributes = new Dictionary<string, object?>
                {
                    ["bufferedAudioBytes"] = 147,
                    ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage() },
                    ["audioTranscriptHint"] = "What's your cloud version?"
                }
            };

            var result = await strategy.TranscribeAsync(turn);

            Assert.Equal("what's your cloud version", result.Text);
            Assert.Equal("local-whispercpp-buffered-audio", result.Provider);
            Assert.Equal(2, runner.Calls.Count);
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task TranscribeAsync_ReturnsEmptyTranscript_WhenWhisperReturnsBlankAudioMarker()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"openjibo-stt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var runner = new FakeExternalProcessRunner("[BLANK_AUDIO]");
            var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "ffmpeg",
                    WhisperCliPath = "whisper-cli",
                    WhisperModelPath = "model.bin",
                    TempDirectory = tempDirectory
                },
                runner);

            var turn = new TurnContext
            {
                TurnId = "turn-local-stt-blank-audio",
                Locale = "en-US",
                Attributes = new Dictionary<string, object?>
                {
                    ["bufferedAudioBytes"] = 147,
                    ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage() }
                }
            };

            var result = await strategy.TranscribeAsync(turn);

            Assert.Equal(string.Empty, result.Text);
            Assert.Equal("local-whispercpp-buffered-audio", result.Provider);
            Assert.False(File.Exists(Path.Combine(tempDirectory, "turn-turn-local-stt-blank-audio.wav")));
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task TranscribeAsync_UsesTranscriptHint_WhenWhisperOnlyHeardRobotSelfAudio()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"openjibo-stt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var runner = new FakeExternalProcessRunner("I heard you.");
            var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "ffmpeg",
                    WhisperCliPath = "whisper-cli",
                    WhisperModelPath = "model.bin",
                    TempDirectory = tempDirectory
                },
                runner);

            var turn = new TurnContext
            {
                TurnId = "turn-local-stt-self-audio-hint",
                Locale = "en-US",
                Attributes = new Dictionary<string, object?>
                {
                    ["bufferedAudioBytes"] = 147,
                    ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage() },
                    ["audioTranscriptHint"] = "What's your cloud version?"
                }
            };

            var result = await strategy.TranscribeAsync(turn);

            Assert.Equal("what's your cloud version", result.Text);
            Assert.Equal("local-whispercpp-buffered-audio", result.Provider);
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task TranscribeAsync_PreservesEmbeddedWakePhraseCommand_WhenRobotSelfAudioPrecedesCommand()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"openjibo-stt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var runner = new FakeExternalProcessRunner(
                "[00:00:00.000 --> 00:00:03.000] Okay, you said, feeling thankful. Hey, Jibo, what's your cloud version?");
            var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "ffmpeg",
                    WhisperCliPath = "whisper-cli",
                    WhisperModelPath = "model.bin",
                    TempDirectory = tempDirectory
                },
                runner);

            var turn = new TurnContext
            {
                TurnId = "turn-local-stt-self-audio-embedded-command",
                Locale = "en-US",
                Attributes = new Dictionary<string, object?>
                {
                    ["bufferedAudioBytes"] = 147,
                    ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage() }
                }
            };

            var result = await strategy.TranscribeAsync(turn);

            Assert.Equal("what's your cloud version", result.Text);
            Assert.Equal("local-whispercpp-buffered-audio", result.Provider);
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task TranscribeAsync_WritesTheRawBufferedPagesToFfmpeg()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"openjibo-stt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var runner = new InspectingExternalProcessRunner();
            var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "ffmpeg",
                    WhisperCliPath = "whisper-cli",
                    WhisperModelPath = "model.bin",
                    TempDirectory = tempDirectory
                },
                runner);

            var pageOne = BuildMinimalOggPage();
            var pageTwo = BuildMinimalOggPage();
            var expected = OggOpusAudioNormalizer.Normalize([pageOne, pageTwo]);

            var turn = new TurnContext
            {
                TurnId = "turn-local-stt-raw-pages",
                Locale = "en-US",
                Attributes = new Dictionary<string, object?>
                {
                    ["bufferedAudioBytes"] = expected.Length,
                    ["bufferedAudioFrames"] = new[] { pageOne, pageTwo }
                }
            };

            var result = await strategy.TranscribeAsync(turn);

            Assert.Equal("tell me a joke", result.Text);
            Assert.Equal(expected, runner.WrittenFfmpegInputBytes);
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData("shared/yes_no")]
    [InlineData("word-of-the-day/surprise")]
    public async Task TranscribeAsync_HandlesShortAnswerTurnsWithoutHittingTheStandardNoiseFloor(string listenRule)
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"openjibo-stt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var runner = new FakeExternalProcessRunner("[00:00:00.000 --> 00:00:01.000] yes.");
            var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "ffmpeg",
                    WhisperCliPath = "whisper-cli",
                    WhisperModelPath = "model.bin",
                    TempDirectory = tempDirectory
                },
                runner);

            var turn = new TurnContext
            {
                TurnId = listenRule == "shared/yes_no"
                    ? "turn-short-yes-no"
                    : "turn-short-word-of-the-day",
                Locale = "en-US",
                Attributes = new Dictionary<string, object?>
                {
                    ["bufferedAudioBytes"] = 47,
                    ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage() },
                    ["listenRules"] = new[] { listenRule }
                }
            };

            var result = await strategy.TranscribeAsync(turn);

            Assert.Equal("yes", result.Text);
            Assert.Equal("local-whispercpp-buffered-audio", result.Provider);
            Assert.Equal(2, runner.Calls.Count);
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task TranscribeAsync_NormalizesLoosePunctuationFromWhisperOutput()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"openjibo-stt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var runner = new FakeExternalProcessRunner("[00:00:00.000 --> 00:00:01.000] - Thank you. - Yes.");
            var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "ffmpeg",
                    WhisperCliPath = "whisper-cli",
                    WhisperModelPath = "model.bin",
                    TempDirectory = tempDirectory
                },
                runner);

            var turn = new TurnContext
            {
                TurnId = "turn-local-stt-punctuation",
                Locale = "en-US",
                Attributes = new Dictionary<string, object?>
                {
                    ["bufferedAudioBytes"] = 147,
                    ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage() }
                }
            };

            var result = await strategy.TranscribeAsync(turn);

            Assert.Equal("thank you yes", result.Text);
            Assert.Equal("local-whispercpp-buffered-audio", result.Provider);
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task TranscribeAsync_Throws_WhenBufferedAudioIsBelowNoiseFloor()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"openjibo-stt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var runner = new FakeExternalProcessRunner();
            var strategy = new LocalWhisperCppBufferedAudioSttStrategy(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "ffmpeg",
                    WhisperCliPath = "whisper-cli",
                    WhisperModelPath = "model.bin",
                    TempDirectory = tempDirectory
                },
                runner);

            var turn = new TurnContext
            {
                TurnId = "turn-local-stt-noise-floor",
                Locale = "en-US",
                Attributes = new Dictionary<string, object?>
                {
                    ["bufferedAudioBytes"] = 47,
                    ["bufferedAudioFrames"] = new[] { BuildMinimalOggPage(), BuildAudioBearingPage() }
                }
            };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => strategy.TranscribeAsync(turn));
            Assert.Contains("too short or noisy", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(runner.Calls);
        }
        finally
        {
            if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true);
        }
    }

    private static byte[] BuildMinimalOggPage()
    {
        return
        [
            0x4F, 0x67, 0x67, 0x53,
            0x00,
            0x02,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x01, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
            0x01,
            0x13,
            0x4F, 0x70, 0x75, 0x73, 0x48, 0x65, 0x61, 0x64, 0x01, 0x01, 0x38, 0x01, 0x80, 0xBB, 0x00, 0x00, 0x00, 0x00,
            0x00
        ];
    }

    private static byte[] BuildAudioBearingPage()
    {
        return
        [
            0x4F, 0x67, 0x67, 0x53,
            0x00,
            0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x01, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
            0x01,
            0x0A,
            0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A
        ];
    }

    private static byte[] BuildMinimalOggPageWithoutOpusHead()
    {
        var page = BuildMinimalOggPage();
        "NotAudio"u8.CopyTo(page.AsSpan(28, 8));
        return page;
    }

    [Fact]
    public void Resolve_UsesWindowsEnvironmentOverrides_WhenConfiguredPathsAreEmpty()
    {
        var resolved = BufferedAudioSttPathResolver.Resolve(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "",
                WhisperCliPath = "",
                WhisperModelPath = ""
            },
            name => name switch
            {
                "OPENJIBO_STT_FFMPEG_PATH" => @"C:\Tools\ffmpeg\bin\ffmpeg.exe",
                "OPENJIBO_STT_WHISPER_CLI_PATH" => @"C:\Tools\whisper-cli\whisper-cli.exe",
                "OPENJIBO_STT_WHISPER_MODEL_PATH" => @"C:\Models\ggml-base.en.bin",
                _ => null
            },
            path => path.StartsWith(@"C:\Tools\", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(@"C:\Models\", StringComparison.OrdinalIgnoreCase),
            null,
            OperatingSystemPlatform.Windows);

        Assert.Equal(@"C:\Tools\ffmpeg\bin\ffmpeg.exe", resolved.FfmpegPath);
        Assert.Equal(@"C:\Tools\whisper-cli\whisper-cli.exe", resolved.WhisperCliPath);
        Assert.Equal(@"C:\Models\ggml-base.en.bin", resolved.WhisperModelPath);
    }

    [Fact]
    public void Resolve_UsesWindowsDiscovery_WhenLegacyLinuxDefaultsAreConfigured()
    {
        const string homeDirectory = @"C:\Users\test";
        var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files\whisper.cpp\build\bin\Release\whisper-cli.exe",
            Path.Combine(homeDirectory, "whisper.cpp", "models", "ggml-base.en.bin")
        };

        var resolved = BufferedAudioSttPathResolver.Resolve(
            new BufferedAudioSttOptions
            {
                EnableLocalWhisperCpp = true,
                FfmpegPath = "/usr/bin/ffmpeg",
                WhisperCliPath = "/usr/bin/whisper.cpp/build/bin/whisper-cli",
                WhisperModelPath = "/usr/bin/whisper.cpp/models/ggml-base.en.bin"
            },
            _ => null,
            existingPaths.Contains,
            homeDirectory,
            OperatingSystemPlatform.Windows);

        Assert.Equal(@"C:\Program Files\ffmpeg\bin\ffmpeg.exe", resolved.FfmpegPath);
        Assert.Equal(@"C:\Program Files\whisper.cpp\build\bin\Release\whisper-cli.exe", resolved.WhisperCliPath);
        Assert.Equal(Path.Combine(homeDirectory, "whisper.cpp", "models", "ggml-base.en.bin"),
            resolved.WhisperModelPath);
    }

    [Fact]
    public void ValidateResolvedDependencies_ThrowsWhenLocalWhisperDependenciesAreMissing()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            BufferedAudioSttPathResolver.ValidateResolvedDependencies(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = @"Z:\definitely-missing\ffmpeg.exe",
                    WhisperCliPath = @"Z:\definitely-missing\whisper-cli.exe",
                    WhisperModelPath = @"Z:\definitely-missing\ggml-base.en.bin"
                },
                _ => null,
                _ => false,
                null,
                OperatingSystemPlatform.Windows));

        Assert.Contains("buffered-audio STT", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OpenJibo:Stt:FfmpegPath", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OpenJibo:Stt:WhisperCliPath", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OpenJibo:Stt:WhisperModelPath", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateResolvedDependencies_ThrowsWhenWhisperBinaryIsNotWhisperCpp()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            BufferedAudioSttPathResolver.ValidateResolvedDependencies(
                new BufferedAudioSttOptions
                {
                    EnableLocalWhisperCpp = true,
                    FfmpegPath = "/tools/ffmpeg",
                    WhisperCliPath = "/tools/python-whisper",
                    WhisperModelPath = "/tools/ggml-base.en.bin"
                },
                _ => null,
                path => path is "/tools/ffmpeg" or "/tools/python-whisper" or "/tools/ggml-base.en.bin",
                null,
                OperatingSystemPlatform.Linux,
                _ => new BufferedAudioSttPathResolver.WhisperCppProbeResult(
                    false,
                    "Help text looks like OpenAI Python whisper, not whisper.cpp.")));

        Assert.Contains("buffered-audio STT", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OpenJibo:Stt:WhisperCliPath", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("whisper.cpp", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Python", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateResolvedDependencies_ThrowsWhenAzureSpeechFfmpegIsMissing()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            BufferedAudioSttPathResolver.ValidateResolvedDependencies(
                new BufferedAudioSttOptions
                {
                    EnableAzureSpeech = true,
                    FfmpegPath = @"Z:\definitely-missing\ffmpeg.exe"
                },
                _ => null,
                _ => false,
                null,
                OperatingSystemPlatform.Windows));

        Assert.Contains("buffered-audio STT", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OpenJibo:Stt:FfmpegPath", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OpenJibo:Stt:WhisperCliPath", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OpenJibo:Stt:WhisperModelPath", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakeExternalProcessRunner(
        string whisperStdOut = "[00:00:00.000 --> 00:00:01.000] tell me a joke")
        : IExternalProcessRunner
    {
        public List<(string FileName, IReadOnlyList<string> Arguments)> Calls { get; } = [];

        public Task<ExternalProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((fileName, arguments));

            if (!string.Equals(fileName, "ffmpeg", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new ExternalProcessResult(0, whisperStdOut, string.Empty));

            var outputPath = arguments[^1];
            File.WriteAllBytes(outputPath, Enumerable.Range(0, 4096).Select(index => (byte)(index % 256)).ToArray());
            return Task.FromResult(new ExternalProcessResult(0, string.Empty, string.Empty));
        }
    }

    private sealed class InspectingExternalProcessRunner : IExternalProcessRunner
    {
        public byte[]? WrittenFfmpegInputBytes { get; private set; }

        public Task<ExternalProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            if (!string.Equals(fileName, "ffmpeg", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new ExternalProcessResult(0,
                    "[00:00:00.000 --> 00:00:01.000] tell me a joke",
                    string.Empty));

            WrittenFfmpegInputBytes = File.ReadAllBytes(arguments[2]);

            File.WriteAllBytes(arguments[^1],
                Enumerable.Range(0, 4096).Select(index => (byte)(index % 256)).ToArray());

            return Task.FromResult(new ExternalProcessResult(0, string.Empty, string.Empty));
        }
    }
}
