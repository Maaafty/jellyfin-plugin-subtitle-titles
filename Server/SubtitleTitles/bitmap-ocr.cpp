#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <optional>
#include <queue>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_set>
#include <fcntl.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#include <vector>
#include <onnxruntime_cxx_api.h>
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/intreadwrite.h>
#include <libavutil/mem.h>
#include <libbluray/bluray.h>
#include <libbluray/filesystem.h>
#include <strings.h>
}

namespace {
using Clock = std::chrono::steady_clock;
constexpr int64_t MiB = 1024 * 1024;
constexpr double fractions[] = {.10, .24, .38, .52, .66, .80, .91};
constexpr double window_seconds = 10;
constexpr size_t region_count = std::size(fractions);
constexpr size_t max_images_per_region = 5;
constexpr int64_t window_bytes = 128 * MiB;
constexpr int64_t track_bytes = 768 * MiB;
constexpr int64_t cpu_budget_ms = 16000; // 在内核 RLIMIT_CPU 硬熔断前干净退出。
constexpr double preroll_seconds = 4;
constexpr int max_width = 4096, max_height = 2160;

struct Limits {
    std::string main;
    std::string companion;
    int64_t remaining = 24 * MiB;
    int64_t total = track_bytes;
    int64_t charged = 0;
    Clock::time_point started = Clock::now();
    bool exhausted = false;

    static int64_t cpu_ms() {
        timespec t{};
        clock_gettime(CLOCK_PROCESS_CPUTIME_ID, &t);
        return t.tv_sec * 1000 + t.tv_nsec / 1000000;
    }

    // 控制单核占空比约为 50%（在 4 核 NAS 上整机平均约 12.5%），避免长时间满载积热。
    void pace() {
        const auto cpu = cpu_ms();
        if (cpu - charged < 25) return;
        charged = cpu;
        std::this_thread::sleep_until(started + std::chrono::milliseconds(cpu * 2));
    }
};

struct Reader { FILE* file; Limits* limits; };
int read_packet(void* opaque, uint8_t* output, int count) {
    auto& r = *static_cast<Reader*>(opaque);
    auto& l = *r.limits;
    l.pace();
    if (l.remaining <= 0 || l.total <= 0) { l.exhausted = true; return AVERROR(EIO); }
    const auto n = std::fread(output, 1, static_cast<size_t>(std::min<int64_t>({count, l.remaining, l.total})), r.file);
    l.remaining -= n;
    l.total -= n;
    return n ? static_cast<int>(n) : std::ferror(r.file) ? AVERROR(EIO) : AVERROR_EOF;
}

int64_t seek_packet(void* opaque, int64_t offset, int whence) {
    auto* f = static_cast<Reader*>(opaque)->file;
    whence &= ~AVSEEK_FORCE;
    if (whence == AVSEEK_SIZE) {
        auto current = ftello(f);
        if (current < 0 || fseeko(f, 0, SEEK_END) != 0) return AVERROR(EIO);
        auto size = ftello(f);
        return fseeko(f, current, SEEK_SET) == 0 ? size : AVERROR(EIO);
    }
    return fseeko(f, offset, whence) == 0 ? ftello(f) : AVERROR(EIO);
}

int open_file_io(Limits& limits, AVIOContext** out, FILE* file) {
    if (!file) return AVERROR(errno);
    if (std::setvbuf(file, nullptr, _IONBF, 0) != 0) {
        std::fclose(file);
        return AVERROR(EIO);
    }
    auto state = std::make_unique<Reader>(Reader{file, &limits});
    auto* buffer = static_cast<uint8_t*>(av_malloc(32768));
    if (buffer) *out = avio_alloc_context(buffer, 32768, 0, state.get(), read_packet, nullptr, seek_packet);
    if (!buffer || !*out) { av_free(buffer); std::fclose(file); return AVERROR(ENOMEM); }
    state.release();
    return 0;
}

int open_io(Limits& limits, AVIOContext** out, const char* url) {
    return open_file_io(limits, out, std::fopen(url, "rb"));
}

void close_io(AVIOContext* io) {
    auto* r = static_cast<Reader*>(io->opaque);
    std::fclose(r->file);
    delete r;
    av_freep(&io->buffer);
    avio_context_free(&io);
}

int open_companion(AVFormatContext* fmt, AVIOContext** out, const char* url, int flags, AVDictionary**) {
    auto& limits = *static_cast<Limits*>(fmt->opaque);
    if (flags != AVIO_FLAG_READ || limits.companion != url) return AVERROR(EINVAL);
    const int fd = open(url, O_RDONLY | O_NONBLOCK | O_CLOEXEC);
    if (fd < 0) return AVERROR(errno);
    struct stat info{};
    if (fstat(fd, &info) != 0 || !S_ISREG(info.st_mode) || info.st_size > 24 * MiB) {
        close(fd);
        return AVERROR(EINVAL);
    }
    auto* file = fdopen(fd, "rb");
    if (!file) {
        close(fd);
        return AVERROR(EIO);
    }
    return open_file_io(limits, out, file);
}

int close_companion(AVFormatContext*, AVIOContext* io) {
    close_io(io);
    return 0;
}

using Input = std::unique_ptr<AVFormatContext, void(*)(AVFormatContext*)>;
void close_input(AVFormatContext* fmt) { avformat_close_input(&fmt); }

constexpr uint64_t bluray_clock = 90000;
constexpr uint64_t m2ts_packet_bytes = 192;
struct BlurayClip {
    uint64_t first_byte, end_byte, start, end, in;
    bool has_pid;

    double time(int64_t pts, AVRational base) const {
        constexpr uint64_t wrap = uint64_t{1} << 33;
        const auto middle = (end - start) / 2;
        const auto ticks = static_cast<uint64_t>(av_rescale_q(pts, base, {1, bluray_clock}));
        const auto local = static_cast<int64_t>((ticks - in - middle + wrap / 2) & (wrap - 1))
            - static_cast<int64_t>(wrap / 2);
        return (static_cast<int64_t>(start + middle) + local) / double(bluray_clock);
    }
};

struct BlurayReader {
    Limits& limits;
    std::unique_ptr<FILE, decltype(&std::fclose)> file{nullptr, std::fclose};
    std::unique_ptr<BLURAY, decltype(&bd_close)> disc{nullptr, bd_close};
    std::vector<BlurayClip> clips{};
};

int read_disc_blocks(void* opaque, void* buffer, int lba, int count) {
    auto& r = *static_cast<BlurayReader*>(opaque);
    constexpr int sector = 2048;
    if (lba < 0 || count <= 0) return -1;
    auto& limits = r.limits;
    limits.pace();
    const auto blocks = std::min<int64_t>({count, limits.remaining / sector, limits.total / sector});
    if (blocks <= 0) { limits.exhausted = true; return -1; }
    if (fseeko(r.file.get(), static_cast<int64_t>(lba) * sector, SEEK_SET) != 0) return -1;
    const auto read = std::fread(buffer, sector, static_cast<size_t>(blocks), r.file.get());
    limits.remaining -= read * sector;
    limits.total -= read * sector;
    return read ? static_cast<int>(read) : -1;
}

struct BluraySlice {
    BlurayReader& reader;
    uint64_t end_byte;
};

int read_bluray(void* opaque, uint8_t* output, int count) {
    auto& slice = *static_cast<BluraySlice*>(opaque);
    auto& r = slice.reader;
    if (r.limits.exhausted) return AVERROR(EIO);
    const auto position = bd_tell(r.disc.get());
    if (position >= slice.end_byte) return AVERROR_EOF;
    uint64_t want = std::min<uint64_t>(count, slice.end_byte - position);
    // BDMV 目录直读时不经过 read_disc_blocks，需在此统一执行 CPU 节流与字节预算扣减。
    if (!r.file) {
        r.limits.pace();
        if (r.limits.remaining <= 0 || r.limits.total <= 0) {
            r.limits.exhausted = true;
            return AVERROR(EIO);
        }
        want = std::min<uint64_t>(want, static_cast<uint64_t>(std::min(r.limits.remaining, r.limits.total)));
    }
    const auto n = bd_read(r.disc.get(), output, want);
    if (!r.file && n > 0) {
        r.limits.remaining -= n;
        r.limits.total -= n;
    }
    return n > 0 ? n : AVERROR(EIO);
}

void close_bluray_io(AVIOContext* io) {
    av_freep(&io->buffer);
    avio_context_free(&io);
}

Input open_bluray_input(BluraySlice& slice, AVIOContext** io) {
    auto* buffer = static_cast<uint8_t*>(av_malloc(32768));
    if (!buffer) return {nullptr, close_input};
    *io = avio_alloc_context(buffer, 32768, 0, &slice, read_bluray, nullptr, nullptr);
    if (!*io) {
        av_free(buffer);
        return {nullptr, close_input};
    }
    auto* fmt = avformat_alloc_context();
    if (!fmt) return {nullptr, close_input};
    fmt->pb = *io;
    fmt->flags |= AVFMT_FLAG_CUSTOM_IO | AVFMT_FLAG_NOPARSE | AVFMT_FLAG_NOFILLIN;
    fmt->probesize = 2 * MiB;
    const auto* format = av_find_input_format("mpegts");
    if (!format) {
        avformat_free_context(fmt);
        return {nullptr, close_input};
    }
    if (avformat_open_input(&fmt, nullptr, format, nullptr) < 0) return {nullptr, close_input};
    return {fmt, close_input};
}

bool open_disc(BlurayReader& r, const char* path) {
    struct stat st{};
    if (stat(path, &st) != 0) return false;
    if (S_ISDIR(st.st_mode)) {
        r.disc.reset(bd_open(path, nullptr));
        if (!r.disc) return false;
    } else if (S_ISREG(st.st_mode)) {
        r.file.reset(std::fopen(path, "rb"));
        r.disc.reset(bd_init());
        if (!r.file || !r.disc || std::setvbuf(r.file.get(), nullptr, _IONBF, 0) != 0
            || !bd_open_stream(r.disc.get(), &r, read_disc_blocks)) return false;
    } else {
        return false;
    }
    const auto* info = bd_get_disc_info(r.disc.get());
    return info && info->bluray_detected && !info->aacs_detected && !info->bdplus_detected && !r.limits.exhausted;
}

int single_playlist(const char* path, Limits& limits) {
    BlurayReader reader{limits};
    if (!open_disc(reader, path)) return 0;
    auto close = [](BD_DIR_H* dir) { dir->close(dir); };
    const std::unique_ptr<BD_DIR_H, decltype(close)> dir(bd_open_dir(reader.disc.get(), "BDMV/PLAYLIST"), close);
    if (!dir) return 0;
    std::string name;
    for (unsigned count = 0; count < 4096; ++count) {
        BD_DIRENT entry{};
        const int result = dir->read(dir.get(), &entry);
        if (limits.exhausted || (reader.file && std::ferror(reader.file.get()))) return 0;
        if (result != 0) {
            if (!name.empty()) std::puts(name.c_str());
            return 0;
        }
        const std::string_view file(entry.d_name, strnlen(entry.d_name, sizeof(entry.d_name)));
        if (file.size() < 5 || strncasecmp(file.data() + file.size() - 5, ".mpls", 5) != 0) continue;
        if (!name.empty() || file.size() != 10 || !file.ends_with(".mpls")
            || !std::all_of(file.begin(), file.begin() + 5, [](char c) { return c >= '0' && c <= '9'; })) return 0;
        name.assign(file);
    }
    return 0;
}

bool open_bluray(BlurayReader& r, const char* path, int playlist, int pid, double& duration) {
    if (!open_disc(r, path)) return false;
    using Title = std::unique_ptr<BLURAY_TITLE_INFO, decltype(&bd_free_title_info)>;
    Title selected(nullptr, bd_free_title_info);
    const auto count = bd_get_titles(r.disc.get(), TITLES_RELEVANT, 180);
    for (uint32_t i = 0; i < count && !r.limits.exhausted; ++i) {
        Title candidate(bd_get_title_info(r.disc.get(), i, 0), bd_free_title_info);
        if (!candidate) continue;
        if (playlist >= 0) {
            if (candidate->playlist != static_cast<uint32_t>(playlist)) continue;
            selected = std::move(candidate);
            break;
        }
        if (!selected || candidate->duration > selected->duration) selected = std::move(candidate);
    }
    if (!selected || r.limits.exhausted || !bd_select_playlist(r.disc.get(), selected->playlist)) return false;
    bool has_pid = false;
    uint64_t byte = 0, time = 0;
    r.clips.reserve(selected->clip_count);
    for (uint32_t i = 0; i < selected->clip_count; ++i) {
        const auto& clip = selected->clips[i];
        if (clip.start_time != time || clip.out_time < clip.in_time) return false;
        const auto end_byte = byte + clip.pkt_count * m2ts_packet_bytes;
        const auto end_time = time + clip.out_time - clip.in_time;
        bool clip_has_pid = false;
        for (uint8_t j = 0; j < clip.pg_stream_count; ++j) clip_has_pid |= clip.pg_streams[j].pid == pid;
        has_pid |= clip_has_pid;
        r.clips.push_back({byte, end_byte, time, end_time, clip.in_time, clip_has_pid});
        byte = end_byte;
        time = end_time;
    }
    duration = time / double(bluray_clock);
    return has_pid && byte > 0 && byte == bd_get_title_size(r.disc.get())
        && time > 0 && time == selected->duration;
}

bool bitmap(AVCodecID id) {
    return id == AV_CODEC_ID_HDMV_PGS_SUBTITLE || id == AV_CODEC_ID_DVD_SUBTITLE
        || id == AV_CODEC_ID_DVB_SUBTITLE || id == AV_CODEC_ID_XSUB;
}

using Decoder = std::unique_ptr<AVCodecContext, void(*)(AVCodecContext*)>;
Decoder open_decoder(const AVStream* stream) {
    const auto* codec = avcodec_find_decoder(stream->codecpar->codec_id);
    Decoder context(avcodec_alloc_context3(codec), [](AVCodecContext* p) { avcodec_free_context(&p); });
    if (!codec || !context || avcodec_parameters_to_context(context.get(), stream->codecpar) < 0) {
        context.reset();
        return context;
    }
    context->thread_count = 1;
    context->pkt_timebase = stream->time_base;
    if (avcodec_open2(context.get(), codec, nullptr) < 0) context.reset();
    return context;
}

struct Subtitle {
    AVSubtitle data{};
    ~Subtitle() { avsubtitle_free(&data); }
};

// ---------------- PP-OCRv5 (ONNX Runtime) 零 OpenCV 推理引擎 ----------------

struct TextBox {
    int x0, y0, x1, y1;
};

struct OcrLine {
    float confidence;
    std::string text;
};

float sample_bilinear(const uint8_t* src, int sw, int sh, float fx, float fy) {
    const int x0 = std::clamp(static_cast<int>(std::floor(fx)), 0, sw - 1);
    const int y0 = std::clamp(static_cast<int>(std::floor(fy)), 0, sh - 1);
    const int x1 = std::min(x0 + 1, sw - 1);
    const int y1 = std::min(y0 + 1, sh - 1);
    const float dx = fx - x0;
    const float dy = fy - y0;
    const float top = src[y0 * sw + x0] * (1.0f - dx) + src[y0 * sw + x1] * dx;
    const float bottom = src[y1 * sw + x0] * (1.0f - dx) + src[y1 * sw + x1] * dx;
    return top * (1.0f - dy) + bottom * dy;
}

class OcrEngine {
public:
    bool init(const std::string& model_dir) {
        try {
            env = std::make_unique<Ort::Env>(ORT_LOGGING_LEVEL_ERROR, "mreel-ocr");
            Ort::SessionOptions opts;
            opts.SetIntraOpNumThreads(1);
            opts.SetInterOpNumThreads(1);
            opts.SetGraphOptimizationLevel(GraphOptimizationLevel::ORT_ENABLE_ALL);

            const std::string det_path = model_dir + "/ch_PP-OCRv5_det_mobile.onnx";
            const std::string rec_path = model_dir + "/ch_PP-OCRv5_rec_mobile.onnx";
            det_session = std::make_unique<Ort::Session>(*env, det_path.c_str(), opts);
            rec_session = std::make_unique<Ort::Session>(*env, rec_path.c_str(), opts);

            Ort::AllocatorWithDefaultOptions alloc;
            det_input_name = det_session->GetInputNameAllocated(0, alloc).get();
            det_output_name = det_session->GetOutputNameAllocated(0, alloc).get();
            rec_input_name = rec_session->GetInputNameAllocated(0, alloc).get();
            rec_output_name = rec_session->GetOutputNameAllocated(0, alloc).get();

            // 优先从 rec.onnx 内置 metadata 读取 character 字典，保证与模型 100% 同步。
            Ort::ModelMetadata meta = rec_session->GetModelMetadata();
            auto chars = meta.LookupCustomMetadataMapAllocated("character", alloc);
            vocab.clear();
            vocab.emplace_back(""); // index 0 = CTC blank
            if (chars && chars.get()[0] != '\0') {
                std::string_view sv(chars.get());
                size_t start = 0;
                while (start <= sv.size()) {
                    const size_t nl = sv.find('\n', start);
                    std::string_view token = nl == std::string_view::npos ? sv.substr(start) : sv.substr(start, nl - start);
                    if (!token.empty() && token.back() == '\r') token.remove_suffix(1);
                    if (!token.empty() || nl != std::string_view::npos) vocab.emplace_back(token);
                    if (nl == std::string_view::npos) break;
                    start = nl + 1;
                }
            } else {
                const std::string dict_path = model_dir + "/ppocrv5_dict.txt";
                FILE* f = std::fopen(dict_path.c_str(), "rb");
                if (!f) return false;
                char buf[256];
                while (std::fgets(buf, sizeof(buf), f)) {
                    size_t len = std::strlen(buf);
                    while (len > 0 && (buf[len - 1] == '\n' || buf[len - 1] == '\r')) --len;
                    vocab.emplace_back(buf, len);
                }
                std::fclose(f);
            }
            vocab.emplace_back(" "); // 末尾空格类（与 RapidOCR CTCLabelDecode 一致）
            return vocab.size() > 100;
        } catch (const std::exception& ex) {
            std::fprintf(stderr, "PP-OCRv5 init failed: %s\n", ex.what());
            return false;
        }
    }

    std::vector<OcrLine> recognize(const uint8_t* gray, int w, int h) {
        std::vector<OcrLine> output;
        if (w < 8 || h < 8) return output;
        constexpr size_t max_boxes_per_frame = 12; // 防止片尾多列演职员表一帧切出过多小框耗尽 NAS CPU 限额。
        std::vector<TextBox> boxes;
        try {
            boxes = detect_lines(gray, w, h);
        } catch (const std::exception& ex) {
            std::fprintf(stderr, "PP-OCRv5 detect failed: %s\n", ex.what());
            return output;
        }
        // 若检测未框出任何行且图像本身呈单行字幕比例，直接整图送识别兜底。
        if (boxes.empty() && h <= 128 && w >= h) {
            boxes.push_back({0, 0, w, h});
        }
        if (boxes.size() > max_boxes_per_frame) {
            boxes.resize(max_boxes_per_frame);
        }
        for (const auto& box : boxes) {
            if (Limits::cpu_ms() >= cpu_budget_ms) break;
            try {
                if (auto line = recognize_crop(gray, w, h, box); line && !line->text.empty()) {
                    output.push_back(std::move(*line));
                }
            } catch (const std::exception& ex) {
                std::fprintf(stderr, "PP-OCRv5 crop failed: %s\n", ex.what());
            }
        }
        return output;
    }

private:
    std::vector<TextBox> detect_lines(const uint8_t* gray, int w, int h) {
        constexpr int max_side = 960;
        float scale = 1.0f;
        const int longest = std::max(w, h);
        if (longest > max_side) scale = static_cast<float>(max_side) / static_cast<float>(longest);
        const int scaled_w = std::max(1, static_cast<int>(std::round(w * scale)));
        const int scaled_h = std::max(1, static_cast<int>(std::round(h * scale)));
        const int dst_w = std::max(32, ((scaled_w + 31) / 32) * 32);
        const int dst_h = std::max(32, ((scaled_h + 31) / 32) * 32);

        const size_t plane = static_cast<size_t>(dst_w) * dst_h;
        std::vector<float> input(plane * 3, 1.0f); // 白底归一化 (255/255 - 0.5)/0.5 = 1.0
        const float inv_x = static_cast<float>(w) / static_cast<float>(scaled_w);
        const float inv_y = static_cast<float>(h) / static_cast<float>(scaled_h);
        for (int y = 0; y < scaled_h; ++y) {
            const float fy = (y + 0.5f) * inv_y - 0.5f;
            for (int x = 0; x < scaled_w; ++x) {
                const float fx = (x + 0.5f) * inv_x - 0.5f;
                const float v = (sample_bilinear(gray, w, h, fx, fy) / 255.0f - 0.5f) / 0.5f;
                const size_t idx = static_cast<size_t>(y) * dst_w + x;
                input[idx] = v;
                input[plane + idx] = v;
                input[plane * 2 + idx] = v;
            }
        }

        const std::array<int64_t, 4> shape{1, 3, dst_h, dst_w};
        Ort::Value tensor = Ort::Value::CreateTensor<float>(mem_info, input.data(), input.size(), shape.data(), shape.size());
        const char* in_names[] = {det_input_name.c_str()};
        const char* out_names[] = {det_output_name.c_str()};
        auto outputs = det_session->Run(Ort::RunOptions{nullptr}, in_names, &tensor, 1, out_names, 1);
        const auto out_shape = outputs[0].GetTensorTypeAndShapeInfo().GetShape();
        if (out_shape.size() != 4 || out_shape[2] <= 0 || out_shape[3] <= 0) return {};
        const int ph = static_cast<int>(out_shape[2]);
        const int pw = static_cast<int>(out_shape[3]);
        const float* prob = outputs[0].GetTensorData<float>();

        constexpr float bin_thresh = 0.30f;
        constexpr float box_thresh = 0.50f;
        constexpr float unclip_ratio = 1.6f;

        std::vector<uint8_t> visited(static_cast<size_t>(pw) * ph, 0);
        std::vector<TextBox> boxes;
        std::queue<std::pair<int, int>> q;
        const float map_to_src_x = static_cast<float>(w) / static_cast<float>(scaled_w);
        const float map_to_src_y = static_cast<float>(h) / static_cast<float>(scaled_h);

        for (int y = 0; y < ph; ++y) {
            for (int x = 0; x < pw; ++x) {
                const size_t start = static_cast<size_t>(y) * pw + x;
                if (visited[start] || prob[start] < bin_thresh) continue;
                visited[start] = 1;
                q.push({x, y});
                int min_x = x, max_x = x, min_y = y, max_y = y;
                double sum_prob = 0;
                int count = 0;
                while (!q.empty()) {
                    const auto [cx, cy] = q.front();
                    q.pop();
                    sum_prob += prob[static_cast<size_t>(cy) * pw + cx];
                    ++count;
                    min_x = std::min(min_x, cx);
                    max_x = std::max(max_x, cx);
                    min_y = std::min(min_y, cy);
                    max_y = std::max(max_y, cy);
                    for (int dy = -1; dy <= 1; ++dy) {
                        for (int dx = -1; dx <= 1; ++dx) {
                            if (dx == 0 && dy == 0) continue;
                            const int nx = cx + dx, ny = cy + dy;
                            if (nx < 0 || ny < 0 || nx >= pw || ny >= ph) continue;
                            const size_t nidx = static_cast<size_t>(ny) * pw + nx;
                            if (!visited[nidx] && prob[nidx] >= bin_thresh) {
                                visited[nidx] = 1;
                                q.push({nx, ny});
                            }
                        }
                    }
                }
                const int bw = max_x - min_x + 1;
                const int bh = max_y - min_y + 1;
                if (bw < 4 || bh < 3 || count < 8) continue;
                if (sum_prob / count < box_thresh) continue;

                // DBNet 盒外扩：恢复缩小后的文本边界并留出少许横向余量防止切字。
                const float expand = (static_cast<float>(bw * bh) * unclip_ratio) / (2.0f * (bw + bh));
                const float ex = std::max(expand, 2.0f);
                const float ey = std::max(expand * 0.9f, 2.0f);
                const int sx0 = std::clamp(static_cast<int>(std::floor((min_x - ex) * map_to_src_x)), 0, w - 1);
                const int sy0 = std::clamp(static_cast<int>(std::floor((min_y - ey) * map_to_src_y)), 0, h - 1);
                const int sx1 = std::clamp(static_cast<int>(std::ceil((max_x + 1 + ex) * map_to_src_x)), sx0 + 1, w);
                const int sy1 = std::clamp(static_cast<int>(std::ceil((max_y + 1 + ey) * map_to_src_y)), sy0 + 1, h);
                if (sx1 - sx0 >= 8 && sy1 - sy0 >= 8) boxes.push_back({sx0, sy0, sx1, sy1});
            }
        }

        // 先按纵向中心严格弱序排序并聚成行，再在每行内按横坐标排序，避免 std::sort 比较器违反传递性导致 UB。
        std::sort(boxes.begin(), boxes.end(), [](const TextBox& a, const TextBox& b) {
            const int ay = a.y0 + a.y1;
            const int by = b.y0 + b.y1;
            if (ay != by) return ay < by;
            if (a.x0 != b.x0) return a.x0 < b.x0;
            return a.x1 < b.x1;
        });

        struct TextLine {
            int center_y = 0;
            int min_h = 0;
            std::vector<TextBox> items;
        };
        std::vector<TextLine> lines;
        for (const auto& box : boxes) {
            const int cy = (box.y0 + box.y1) / 2;
            const int bh = box.y1 - box.y0;
            if (!lines.empty()) {
                auto& line = lines.back();
                const int thresh = std::max(6, std::min(line.min_h, bh) / 2);
                if (std::abs(cy - line.center_y) <= thresh) {
                    line.items.push_back(box);
                    line.min_h = std::min(line.min_h, bh);
                    continue;
                }
            }
            lines.push_back({cy, bh, {box}});
        }

        std::vector<TextBox> ordered;
        ordered.reserve(boxes.size());
        for (auto& line : lines) {
            std::sort(line.items.begin(), line.items.end(), [](const TextBox& a, const TextBox& b) {
                if (a.x0 != b.x0) return a.x0 < b.x0;
                return a.y0 < b.y0;
            });
            for (const auto& box : line.items) ordered.push_back(box);
        }

        std::vector<TextBox> merged;
        for (const auto& box : ordered) {
            if (!merged.empty()) {
                auto& prev = merged.back();
                const int overlap_y = std::min(prev.y1, box.y1) - std::max(prev.y0, box.y0);
                const int min_h = std::min(prev.y1 - prev.y0, box.y1 - box.y0);
                const int gap_x = box.x0 - prev.x1;
                if (overlap_y > min_h / 2 && gap_x <= std::max(16, min_h * 2)) {
                    prev.x0 = std::min(prev.x0, box.x0);
                    prev.y0 = std::min(prev.y0, box.y0);
                    prev.x1 = std::max(prev.x1, box.x1);
                    prev.y1 = std::max(prev.y1, box.y1);
                    continue;
                }
            }
            merged.push_back(box);
        }
        return merged;
    }

    std::optional<OcrLine> recognize_crop(const uint8_t* gray, int img_w, int img_h, const TextBox& box) {
        constexpr int rec_h = 48;
        constexpr int max_rec_w = 1024;
        const int cw = box.x1 - box.x0;
        const int ch = box.y1 - box.y0;
        if (cw < 4 || ch < 4) return std::nullopt;
        const int rec_w = std::clamp(static_cast<int>(std::ceil(rec_h * (static_cast<float>(cw) / static_cast<float>(ch)))), 16, max_rec_w);
        const size_t plane = static_cast<size_t>(rec_w) * rec_h;
        std::vector<float> input(plane * 3);
        const float inv_x = static_cast<float>(cw) / static_cast<float>(rec_w);
        const float inv_y = static_cast<float>(ch) / static_cast<float>(rec_h);

        for (int y = 0; y < rec_h; ++y) {
            const float fy = box.y0 + (y + 0.5f) * inv_y - 0.5f;
            for (int x = 0; x < rec_w; ++x) {
                const float fx = box.x0 + (x + 0.5f) * inv_x - 0.5f;
                const float v = (sample_bilinear(gray, img_w, img_h, fx, fy) / 255.0f - 0.5f) / 0.5f;
                const size_t idx = static_cast<size_t>(y) * rec_w + x;
                input[idx] = v;
                input[plane + idx] = v;
                input[plane * 2 + idx] = v;
            }
        }

        const std::array<int64_t, 4> shape{1, 3, rec_h, rec_w};
        Ort::Value tensor = Ort::Value::CreateTensor<float>(mem_info, input.data(), input.size(), shape.data(), shape.size());
        const char* in_names[] = {rec_input_name.c_str()};
        const char* out_names[] = {rec_output_name.c_str()};
        auto outputs = rec_session->Run(Ort::RunOptions{nullptr}, in_names, &tensor, 1, out_names, 1);
        const auto out_shape = outputs[0].GetTensorTypeAndShapeInfo().GetShape();
        if (out_shape.size() != 3 || out_shape[1] <= 0 || out_shape[2] <= 0) return std::nullopt;

        const size_t steps = static_cast<size_t>(out_shape[1]);
        const size_t classes = static_cast<size_t>(out_shape[2]);
        const float* probs = outputs[0].GetTensorData<float>();

        std::string text;
        double prob_sum = 0;
        size_t char_count = 0;
        size_t prev_idx = 0;
        for (size_t t = 0; t < steps; ++t) {
            const float* row = probs + t * classes;
            size_t best_idx = 0;
            float best_val = row[0];
            for (size_t c = 1; c < classes; ++c) {
                if (row[c] > best_val) {
                    best_val = row[c];
                    best_idx = c;
                }
            }
            if (best_idx != 0 && best_idx != prev_idx && best_idx < vocab.size()) {
                text += vocab[best_idx];
                prob_sum += best_val;
                ++char_count;
            }
            prev_idx = best_idx;
        }
        // 清理首尾空白及换行控制符。
        while (!text.empty() && (text.front() == ' ' || text.front() == '\t')) text.erase(text.begin());
        while (!text.empty() && (text.back() == ' ' || text.back() == '\t' || text.back() == '\r' || text.back() == '\n')) text.pop_back();
        if (text.empty() || char_count == 0 || text.find_first_of("\r\n\f") != std::string::npos) return std::nullopt;
        const float confidence = static_cast<float>(std::clamp((prob_sum / char_count) * 100.0, 0.0, 100.0));
        return OcrLine{confidence, std::move(text)};
    }

    Ort::MemoryInfo mem_info{Ort::MemoryInfo::CreateCpu(OrtArenaAllocator, OrtMemTypeDefault)};
    std::unique_ptr<Ort::Env> env;
    std::unique_ptr<Ort::Session> det_session;
    std::unique_ptr<Ort::Session> rec_session;
    std::string det_input_name, det_output_name;
    std::string rec_input_name, rec_output_name;
    std::vector<std::string> vocab;
};

void emit_ocr(OcrEngine& ocr, const uint8_t* pixels, int w, int h,
              Limits& limits, size_t region, size_t& readable) {
    limits.pace();
    auto lines = ocr.recognize(pixels, w, h);
    bool first = true;
    for (const auto& line : lines) {
        if (line.text.empty() || line.confidence <= 0) continue;
        if (first) {
            std::printf("%zu\n", region);
            first = false;
        }
        std::printf("%d\t%s\n", static_cast<int>(std::round(line.confidence)), line.text.c_str());
    }
    if (!first) {
        std::putchar('\f');
        std::fflush(stdout); // 逐帧立即刷盘，防止后续帧超时退出时丢失前面已识别出的文本。
        ++readable;
    }
    limits.pace();
}

int test_pgm_image(const char* pgm_path, const char* model_dir) {
    FILE* f = std::fopen(pgm_path, "rb");
    if (!f) return 3;
    char magic[3]{};
    int w = 0, h = 0, maxval = 0;
    if (std::fscanf(f, "%2s %d %d %d", magic, &w, &h, &maxval) != 4
        || std::strcmp(magic, "P5") != 0 || w <= 0 || h <= 0 || w > max_width || h > max_height || maxval != 255) {
        std::fclose(f);
        return 3;
    }
    std::fgetc(f); // 跳过单字节空白分隔符
    std::vector<uint8_t> pixels(static_cast<size_t>(w) * h);
    const bool ok = std::fread(pixels.data(), 1, pixels.size(), f) == pixels.size();
    std::fclose(f);
    if (!ok) return 3;

    OcrEngine ocr;
    if (!ocr.init(model_dir)) return 2;
    const auto t0 = Clock::now();
    auto lines = ocr.recognize(pixels.data(), w, h);
    const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - t0).count();
    for (const auto& line : lines) {
        std::printf("%d\t%s\n", static_cast<int>(std::round(line.confidence)), line.text.c_str());
    }
    std::fprintf(stderr, "ppocrv5 image test: %zu lines, %lld ms\n", lines.size(), static_cast<long long>(ms));
    return 0;
}

bool recognize(OcrEngine& ocr, const AVSubtitle& sub, std::unordered_set<std::string>& seen,
               Limits& limits, size_t region, size_t& readable) {
    int x = max_width, y = max_height, right = 0, bottom = 0;
    for (unsigned i = 0; i < sub.num_rects; ++i) {
        const auto& r = *sub.rects[i];
        if (r.type != SUBTITLE_BITMAP || !r.data[0] || !r.data[1] || r.w <= 0 || r.h <= 0 || r.linesize[0] < r.w
            || r.x < 0 || r.y < 0 || r.x > max_width || r.y > max_height || r.w > max_width - r.x || r.h > max_height - r.y) return false;
        x = std::min(x, r.x); y = std::min(y, r.y);
        right = std::max(right, r.x + r.w); bottom = std::max(bottom, r.y + r.h);
    }
    if (right <= x || bottom <= y) return false;
    const int w = right - x + 16, h = bottom - y + 16;
    std::string pixels(static_cast<size_t>(w) * h, '\xff');
    for (unsigned i = 0; i < sub.num_rects; ++i) {
        const auto& r = *sub.rects[i];
        uint8_t gray[256];
        for (int j = 0; j < 256; ++j) {
            uint32_t color = 0;
            if (j < r.nb_colors) std::memcpy(&color, r.data[1] + j * 4, 4);
            unsigned brightness = std::max({color & 255, (color >> 8) & 255, (color >> 16) & 255});
            gray[j] = 255 - ((color >> 24) * brightness / 255);
        }
        for (int row = 0; row < r.h; ++row) {
            auto* dest = pixels.data() + (r.y - y + 8 + row) * w + r.x - x + 8;
            const auto* src = r.data[0] + row * r.linesize[0];
            for (int col = 0; col < r.w; ++col) dest[col] = std::min(static_cast<uint8_t>(dest[col]), gray[src[col]]);
        }
    }
    auto key = std::to_string(w) + ":" + std::to_string(h) + ":" + std::to_string(std::hash<std::string>{}(pixels));
    if (!seen.insert(std::move(key)).second) return false;
    const auto* data = reinterpret_cast<const uint8_t*>(pixels.data());
    emit_ocr(ocr, data, w, h, limits, region, readable);
    return true;
}

struct Region {
    double from, probe_end, end;
    double resume = 0;
    double yield = 0;
    size_t images = 0;
};

struct AnimationTracker {
    double last_pts = -1.;
    size_t run = 0;
    size_t short_gaps = 0;
    size_t bursts = 0;

    void reset_stream() {
        last_pts = -1.;
        run = 0;
    }

    void observe(double pts) {
        if (pts < 0.) return;
        if (last_pts >= 0.) {
            const double dt = pts - last_pts;
            // 逐帧淡入淡出 / 位移 / 标题动画会在 <=120ms 内连续刷新显示帧；普通官方字幕几乎永远不会出现。
            if (dt > 0.001 && dt <= 0.12) {
                ++short_gaps;
                ++run;
                if (run == 3) ++bursts;
            } else if (dt > 0.12 || dt < -0.001) {
                run = 0;
            }
        }
        last_pts = pts;
    }

    bool confirmed() const { return bursts >= 2 && short_gaps >= 12; }
};

bool is_animation_display_packet(const AVPacket* packet, AVCodecID codec_id) {
    if (!packet || !packet->data || packet->size <= 0) return false;
    // 蓝光 M2TS/MPEG-TS 按单段拆包（ODS 段首字节直接为 0x15）；
    // MKV 把整组 Display Set（PCS 0x16 + WDS 0x17 + PDS 0x14 + ODS 0x15 + END 0x80）合在一个包内。
    // 按段头 [type:1][len:2BE][payload:len] 遍历，只要包含 0x15 (ODS) 即为有画面的显示帧（清屏包无 ODS）。
    if (codec_id == AV_CODEC_ID_HDMV_PGS_SUBTITLE) {
        size_t pos = 0;
        const size_t size = static_cast<size_t>(packet->size);
        while (pos + 3 <= size) {
            const uint8_t seg_type = packet->data[pos];
            const size_t seg_len = (static_cast<size_t>(packet->data[pos + 1]) << 8) | packet->data[pos + 2];
            if (seg_type == 0x15) return true;
            if (pos + 3 + seg_len > size) break;
            pos += 3 + seg_len;
        }
        return false;
    }
    return packet->size > 64;
}

int scan(AVFormatContext* fmt, AVStream* stream, BlurayReader* bluray, int pid,
         OcrEngine& ocr, Limits& limits, double duration, bool raw_sup) {
    AVPacket* packet = av_packet_alloc();
    if (!packet) return 2;
    std::unique_ptr<AVPacket, void(*)(AVPacket*)> holder(packet, [](AVPacket* p) { av_packet_free(&p); });
    const double origin = !fmt || fmt->start_time == AV_NOPTS_VALUE || raw_sup
        ? 0 : fmt->start_time / double(AV_TIME_BASE);
    std::unordered_set<std::string> seen;
    std::array<Region, region_count> regions{};
    AnimationTracker anim;
    size_t attempts = 0, visited = 0, readable = 0;
    size_t subtitle_packets = 0;
    double prior_end = 0;
    for (size_t i = 0; i < regions.size(); ++i) {
        const double center = duration * fractions[i];
        const double from = std::max(prior_end, std::max(0., center - window_seconds / 2));
        const double until = std::min(duration, center + window_seconds / 2);
        const double boundary = i + 1 < regions.size() ? duration * (fractions[i] + fractions[i + 1]) / 2 : duration;
        regions[i] = {from, until, std::max(until, boundary)};
        prior_end = until;
    }

    auto decode = [&](AVCodecContext* decoder, Subtitle& sub) {
        int got = 0;
        return avcodec_decode_subtitle2(decoder, &sub.data, &got, packet) >= 0 && got;
    };

    auto seek_window = [&](size_t region, double from, double until, int64_t cpu_end, bool extend) {
        if (until <= from || limits.total <= 0 || Limits::cpu_ms() >= cpu_end || regions[region].images >= max_images_per_region) return from;
        ++attempts;
        limits.remaining = window_bytes;
        limits.exhausted = false;
        double last_new = from, resume = from;
        enum class Result { complete, eof, paused };
        auto read_window = [&](AVFormatContext* input, AVStream* target, const BlurayClip* clip) {
            auto decoder = open_decoder(target);
            if (!decoder) return Result::paused;
            anim.reset_stream();
            while (Limits::cpu_ms() < cpu_end && !limits.exhausted && regions[region].images < max_images_per_region) {
                const auto read = av_read_frame(input, packet);
                if (read < 0) return read == AVERROR_EOF && !limits.exhausted ? Result::eof : Result::paused;
                limits.pace();
                const bool selected = packet->stream_index == target->index;
                const auto pts = packet->pts == AV_NOPTS_VALUE ? packet->dts : packet->pts;
                const auto base = input->streams[packet->stream_index]->time_base;
                const auto at = pts == AV_NOPTS_VALUE ? -1. : clip ? clip->time(pts, base) : pts * av_q2d(base) - origin;
                const bool stop = at >= until && (selected || at >= until + 2);
                const bool quiet = extend && at >= last_new + window_seconds
                    && (selected || at >= last_new + window_seconds + 2);
                if (selected && !stop && !quiet && (clip || at < 0 || at >= from - preroll_seconds)) {
                    const bool keep = at >= from && at < until && (!clip ||
                        (at >= clip->start / double(bluray_clock) && at < clip->end / double(bluray_clock)));
                    if (keep) {
                        ++subtitle_packets;
                        if (is_animation_display_packet(packet, target->codecpar->codec_id)) anim.observe(at);
                    }
                    Subtitle sub;
                    if (decode(decoder.get(), sub) && keep
                        && recognize(ocr, sub.data, seen, limits, region, readable)) {
                        last_new = std::max(last_new, at);
                        ++regions[region].images;
                    }
                    if (keep) resume = std::max(resume, at);
                }
                av_packet_unref(packet);
                if (stop || regions[region].images >= max_images_per_region) return Result::complete;
                if (quiet) break;
            }
            return Result::paused;
        };

        const auto seek = std::max(0., from - preroll_seconds);
        if (!bluray) {
            if (av_seek_frame(fmt, -1, static_cast<int64_t>((origin + seek) * AV_TIME_BASE), AVSEEK_FLAG_BACKWARD) < 0)
                return from;
            ++visited;
            const auto result = read_window(fmt, stream, nullptr);
            if (result == Result::eof) return regions[region].end;
            return result == Result::complete ? until : std::min(until, resume);
        }

        const auto tick = static_cast<uint64_t>(seek * bluray_clock);
        const auto& clips = bluray->clips;
        bool opened = false;
        for (auto it = std::upper_bound(clips.begin(), clips.end(), tick,
                 [](uint64_t t, const BlurayClip& clip) { return t < clip.end; }); it != clips.end(); ++it) {
            if (it->start / double(bluray_clock) >= until || limits.exhausted || Limits::cpu_ms() >= cpu_end
                || regions[region].images >= max_images_per_region) break;
            if (!it->has_pid || it->first_byte == it->end_byte || it->start == it->end) continue;
            const auto disc = bluray->disc.get();
            const auto pos = tick <= it->start
                ? bd_seek_playitem(disc, static_cast<unsigned>(it - clips.begin())) : bd_seek_time(disc, tick);
            if (pos < 0 || static_cast<uint64_t>(pos) < it->first_byte || static_cast<uint64_t>(pos) >= it->end_byte) continue;
            BluraySlice slice{*bluray, it->end_byte};
            std::unique_ptr<AVIOContext, decltype(&close_bluray_io)> input_io(nullptr, close_bluray_io);
            AVIOContext* io = nullptr;
            auto input = open_bluray_input(slice, &io);
            input_io.reset(io);
            if (!input || limits.exhausted) continue;
            AVStream* target = nullptr;
            for (unsigned i = 0; i < input->nb_streams; ++i) {
                auto* candidate = input->streams[i];
                if (candidate->id != pid || candidate->codecpar->codec_id != AV_CODEC_ID_HDMV_PGS_SUBTITLE) continue;
                if (target) return from;
                target = candidate;
            }
            if (!target) continue;
            if (!opened) {
                ++visited;
                opened = true;
            }
            const auto result = read_window(input.get(), target, &*it);
            if (result == Result::complete) return until;
            if (result == Result::paused) break;
            resume = std::max(resume, it->end / double(bluray_clock));
        }
        return std::min(until, resume);
    };

    if (raw_sup) {
        auto decoder = open_decoder(stream);
        if (!decoder) return 3;
        ++attempts;
        ++visited;
        anim.reset_stream();
        while (Limits::cpu_ms() < cpu_budget_ms && av_read_frame(fmt, packet) >= 0) {
            Subtitle sub;
            const bool display = decode(decoder.get(), sub);
            av_packet_unref(packet);
            if (!display || sub.data.pts == AV_NOPTS_VALUE) continue;
            const double at = sub.data.pts / double(AV_TIME_BASE);
            if (sub.data.num_rects > 0 && at <= 360.) anim.observe(at);
            if (at >= regions.back().probe_end) break;
            for (size_t i = 0; i < regions.size(); ++i) {
                const auto& r = regions[i];
                if (at < r.from || at >= r.probe_end || r.images >= max_images_per_region) continue;
                ++subtitle_packets;
                if (sub.data.num_rects > 0 && at > 360.) anim.observe(at);
                if (recognize(ocr, sub.data, seen, limits, i, readable)) ++regions[i].images;
                break;
            }
        }
    } else {
        const auto probe_cpu = cpu_budget_ms / 2;
        for (size_t i = 0; i < regions.size(); ++i) {
            auto& r = regions[i];
            const auto before = limits.total;
            const auto now = Limits::cpu_ms();
            const auto cpu_end = now + std::max<int64_t>(0, probe_cpu - now) / static_cast<int64_t>(regions.size() - i);
            r.resume = seek_window(i, r.from, r.probe_end, cpu_end, false);
            r.yield = static_cast<double>(r.images) / std::max<int64_t>(32768, before - limits.total);
        }
        std::array<size_t, region_count> order{};
        for (size_t i = 0; i < order.size(); ++i) order[i] = i;
        std::stable_sort(order.begin(), order.end(), [&](size_t a, size_t b) { return regions[a].yield > regions[b].yield; });
        for (const auto i : order) {
            const auto& r = regions[i];
            if (r.from >= r.probe_end || r.images >= max_images_per_region) continue;
            if (r.images) {
                seek_window(i, r.resume, r.end, cpu_budget_ms, true);
            } else if (r.probe_end < r.end) {
                const double start = (r.probe_end + r.end) / 2;
                seek_window(i, start, r.end, cpu_budget_ms, true);
            }
        }

        // 若全片 7 点抽样尚未确认特效动画，轻量扫描片头 0~6 分钟纯包时间戳（不解码、不 OCR），命中即早停。
        if (!anim.confirmed() && duration >= 120.) {
            const double intro_until = std::min(duration, 360.);
            const int64_t intro_cpu_end = std::min<int64_t>(cpu_budget_ms + 2500, Limits::cpu_ms() + 2500);
            const int64_t saved_total = limits.total;
            limits.total = std::max<int64_t>(saved_total, 256 * MiB);
            limits.remaining = 256 * MiB;
            limits.exhausted = false;
            auto scan_intro_packets = [&](AVFormatContext* input, AVStream* target, const BlurayClip* clip) {
                anim.reset_stream();
                while (Limits::cpu_ms() < intro_cpu_end && !limits.exhausted && !anim.confirmed()) {
                    const auto read = av_read_frame(input, packet);
                    if (read < 0) break;
                    limits.pace();
                    const bool selected = packet->stream_index == target->index;
                    const auto pts = packet->pts == AV_NOPTS_VALUE ? packet->dts : packet->pts;
                    const auto base = input->streams[packet->stream_index]->time_base;
                    const auto at = pts == AV_NOPTS_VALUE ? -1. : clip ? clip->time(pts, base) : pts * av_q2d(base) - origin;
                    const bool stop = at >= intro_until && (selected || at >= intro_until + 2);
                    if (selected && !stop && at >= 0. && at < intro_until
                        && (!clip || (at >= clip->start / double(bluray_clock) && at < clip->end / double(bluray_clock)))
                        && is_animation_display_packet(packet, target->codecpar->codec_id)) {
                        anim.observe(at);
                    }
                    av_packet_unref(packet);
                    if (stop) break;
                }
            };
            if (!bluray) {
                if (av_seek_frame(fmt, -1, static_cast<int64_t>(origin * AV_TIME_BASE), AVSEEK_FLAG_BACKWARD) >= 0)
                    scan_intro_packets(fmt, stream, nullptr);
            } else {
                const auto& clips = bluray->clips;
                for (auto it = clips.begin(); it != clips.end() && !anim.confirmed() && !limits.exhausted
                     && Limits::cpu_ms() < intro_cpu_end; ++it) {
                    if (it->start / double(bluray_clock) >= intro_until) break;
                    if (!it->has_pid || it->first_byte == it->end_byte || it->start == it->end) continue;
                    const auto pos = bd_seek_playitem(bluray->disc.get(), static_cast<unsigned>(it - clips.begin()));
                    if (pos < 0 || static_cast<uint64_t>(pos) < it->first_byte || static_cast<uint64_t>(pos) >= it->end_byte) continue;
                    BluraySlice slice{*bluray, it->end_byte};
                    std::unique_ptr<AVIOContext, decltype(&close_bluray_io)> input_io(nullptr, close_bluray_io);
                    AVIOContext* io = nullptr;
                    auto input = open_bluray_input(slice, &io);
                    input_io.reset(io);
                    if (!input || limits.exhausted) continue;
                    AVStream* target = nullptr;
                    for (unsigned j = 0; j < input->nb_streams; ++j) {
                        auto* candidate = input->streams[j];
                        if (candidate->id == pid && candidate->codecpar->codec_id == AV_CODEC_ID_HDMV_PGS_SUBTITLE) {
                            target = candidate;
                            break;
                        }
                    }
                    if (target) scan_intro_packets(input.get(), target, &*it);
                }
            }
            limits.total = std::min(saved_total, limits.total);
        }
    }
    if (anim.confirmed()) std::printf("#effects:full\f");
    size_t productive = 0;
    for (const auto& r : regions) productive += r.images > 0;
    std::fprintf(stderr, "bitmap OCR (PP-OCRv5): %zu images, %zu readable, %zu productive regions, %zu subtitle packets, %zu/%zu windows, anim bursts=%zu short_gaps=%zu, %lld bytes, %lld CPU ms\n",
                 seen.size(), readable, productive, subtitle_packets, visited, attempts, anim.bursts, anim.short_gaps,
                 static_cast<long long>(track_bytes - limits.total),
                 static_cast<long long>(Limits::cpu_ms()));
    return visited ? 0 : 3;
}
} // namespace

int main(int argc, char** argv) {
    const bool playlist_mode = argc == 3 && std::strcmp(argv[1], "--single-playlist") == 0;
    const bool image_mode = argc == 4 && std::strcmp(argv[1], "--image") == 0;
    const bool bluray_mode = argc > 1 && std::strcmp(argv[1], "--bluray") == 0;
    if (!playlist_mode && !image_mode && (bluray_mode ? argc != 7 && argc != 8 : argc != 5 && argc != 6)) return 2;
    rlimit cpu{24, 24};
    if (setrlimit(RLIMIT_CPU, &cpu) != 0) return 2;
#ifdef __linux__
    rlimit memory{2048 * MiB, 2048 * MiB};
    if (setrlimit(RLIMIT_AS, &memory) != 0) return 2;
#endif
    av_log_set_level(AV_LOG_FATAL);
    av_max_alloc(32 * MiB);
    Limits limits;
    if (playlist_mode) return single_playlist(argv[2], limits);
    if (image_mode) return test_pgm_image(argv[2], argv[3]);
    limits.main = argv[bluray_mode ? 2 : 1];
    const bool vobsub = !bluray_mode && (limits.main.ends_with(".idx") || limits.main.ends_with(".IDX"));
    if (vobsub) limits.companion = limits.main.substr(0, limits.main.size() - 4)
        + (limits.main.ends_with(".IDX") ? ".SUB" : ".sub");
    const auto index = std::atoi(argv[bluray_mode ? 4 : 2]);
    double duration = std::atof(argv[bluray_mode ? 5 : 3]);
    if (!std::isfinite(duration) || (!bluray_mode && duration <= 0)) return 2;
    BlurayReader bluray{limits};
    if (bluray_mode && (index <= 0 || index >= 8192
        || !open_bluray(bluray, limits.main.c_str(), std::atoi(argv[3]), index, duration))) {
        std::fprintf(stderr, "Blu-ray ISO is unreadable, encrypted, or does not contain the requested subtitle PID\n");
        return 3;
    }
    if (bluray_mode) {
        OcrEngine ocr;
        if (!ocr.init(argv[6])) return 2;
        return scan(nullptr, nullptr, &bluray, index, ocr, limits, duration, false);
    }
    AVIOContext* io = nullptr;
    if (open_io(limits, &io, limits.main.c_str()) < 0) return 3;
    const std::unique_ptr<AVIOContext, decltype(&close_io)> input_io(io, close_io);
    AVFormatContext* raw = avformat_alloc_context();
    if (!raw) return 2;
    AVDictionary* options = nullptr;
    av_dict_set(&options, "format_whitelist", vobsub ? "vobsub,mpeg" : "matroska,mov,avi,mpegts,mpeg,sup", 0);
    if (vobsub) {
        av_dict_set(&options, "protocol_blacklist", "file", 0);
        raw->opaque = &limits;
        raw->io_open = open_companion;
        raw->io_close2 = close_companion;
    }
    raw->pb = io;
    raw->flags |= AVFMT_FLAG_CUSTOM_IO;
    raw->probesize = 2 * MiB;
    raw->max_analyze_duration = 2 * AV_TIME_BASE;
    raw->skip_estimate_duration_from_pts = 1;
    const auto* format = vobsub ? av_find_input_format("vobsub") : nullptr;
    const int opened = avformat_open_input(&raw, limits.main.c_str(), format, &options);
    av_dict_free(&options);
    if (opened < 0) return 3;
    Input fmt(raw, close_input);
    if (!fmt->pb || !(fmt->pb->seekable & AVIO_SEEKABLE_NORMAL)) return 3;
    const bool transport_stream = std::strcmp(fmt->iformat->name, "mpegts") == 0;
    if (transport_stream) avformat_find_stream_info(fmt.get(), nullptr);
    AVStream* stream = nullptr;
    for (unsigned attempt = 0; attempt < 2 && !stream; ++attempt) {
        if (attempt && !transport_stream) avformat_find_stream_info(fmt.get(), nullptr);
        for (unsigned i = 0; i < fmt->nb_streams; ++i)
            if ((index < 0 || static_cast<unsigned>(index) == i) && bitmap(fmt->streams[i]->codecpar->codec_id)) {
                if (stream) return 3;
                stream = fmt->streams[i];
            }
    }
    if (!stream || limits.exhausted) return 3;
    if (!avcodec_find_decoder(stream->codecpar->codec_id)) return 3;
    OcrEngine ocr;
    if (!ocr.init(argv[4])) return 2;
    return scan(fmt.get(), stream, nullptr, 0, ocr, limits, duration, std::strcmp(fmt->iformat->name, "sup") == 0);
}
