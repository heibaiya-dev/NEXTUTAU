#include "continuous_noise.h"

#include <algorithm>
#include <cmath>
#include <random>

#include "world/fft.h"

namespace worldline {

namespace {

constexpr double kPi = 3.14159265358979323846;

std::vector<double> Window(int hop) {
  int n = 2 * hop;
  std::vector<double> w(n);
  for (int i = 0; i < n; ++i) {
    w[i] = 0.5 - 0.5 * std::cos(2 * kPi * i / (n - 1));
  }
  return w;
}

double SumSquares(const std::vector<double>& w) {
  double sum = 0;
  for (double v : w) sum += v * v;
  return sum;
}

// Forward and inverse real FFTs of one size on shared buffers.
class FrameFft {
 public:
  explicit FrameFft(int n)
      : time_(n), spectrum_(new fft_complex[n / 2 + 1]) {
    forward_ = fft_plan_dft_r2c_1d(n, time_.data(), spectrum_, FFT_ESTIMATE);
    inverse_ = fft_plan_dft_c2r_1d(n, spectrum_, time_.data(), FFT_ESTIMATE);
  }
  ~FrameFft() {
    fft_destroy_plan(forward_);
    fft_destroy_plan(inverse_);
    delete[] spectrum_;
  }
  FrameFft(const FrameFft&) = delete;
  FrameFft& operator=(const FrameFft&) = delete;

  const std::vector<double>& time() const { return time_; }
  // Unnormalized, as FFTW: the caller divides by n.
  void Inverse() { fft_execute(inverse_); }

  // Clip once per frame, not once per sample. Zero only the two margins.
  fft_complex* Forward(const double* y, int length, int i, int hop,
                       const std::vector<double>& w) {
    const int nwin = static_cast<int>(w.size());
    const int start = static_cast<int>(time_.size()) / 2 - nwin / 2;
    const int lo = i * hop - nwin / 2;
    const int first = std::clamp(-lo, 0, nwin);
    const int end = std::clamp(length - lo, first, nwin);
    std::fill(time_.begin(), time_.begin() + start + first, 0.0);
    for (int j = first; j < end; ++j) {
      time_[start + j] = y[lo + j] * w[j];
    }
    std::fill(time_.begin() + start + end, time_.end(), 0.0);
    fft_execute(forward_);
    return spectrum_;
  }

  void Power(double* output, int bins) const {
    for (int k = 0; k < bins; ++k) {
      const auto& s = spectrum_[k];
      output[k] = s[0] * s[0] + s[1] * s[1];
    }
  }

 private:
  std::vector<double> time_;
  fft_complex* spectrum_;
  fft_plan forward_;
  fft_plan inverse_;
};

// Keep the original sliding sum order, including edge replication, with one
// reusable padded row per call rather than a fresh allocation for every FFT.
void SmoothRow(double* p, int bins, int width, std::vector<double>& row) {
  if (width <= 1 || bins <= 0) return;
  const int pad = width / 2;
  row.resize(bins + 2 * pad);
  std::fill_n(row.begin(), pad, p[0]);
  std::copy_n(p, bins, row.begin() + pad);
  std::fill_n(row.begin() + pad + bins, pad, p[bins - 1]);
  double sum = 0;
  for (int k = 0; k < width; ++k) sum += row[k];
  for (int k = 0; k < bins; ++k) {
    p[k] = sum / width;
    if (k + 1 < bins) sum += row[k + width] - row[k];
  }
}

// Match the target's loudest quarter. Reuse the synthesis plan and consume
// measured power in frame/bin order, without allocating a second spectrogram.
void Relevel(std::vector<double>& y, const double* target, int num_frames,
             int hop, int bins, const std::vector<double>& w, FrameFft& fft) {
  size_t count = static_cast<size_t>(num_frames) * bins;
  if (count == 0) return;
  double threshold;
  {
    std::vector<double> sorted(target, target + count);
    size_t q = static_cast<size_t>(0.75 * (count - 1));
    std::nth_element(sorted.begin(), sorted.begin() + q, sorted.end());
    threshold = sorted[q];
  }
  double want = 0, have = 0;
  for (int i = 0; i < num_frames; ++i) {
    const double* t = target + static_cast<size_t>(i) * bins;
    if (std::none_of(t, t + bins, [threshold](double v) {
          return v >= threshold;
        })) continue;
    auto* s = fft.Forward(y.data(), static_cast<int>(y.size()), i, hop, w);
    for (int k = 0; k < bins; ++k) {
      if (t[k] >= threshold) {
        want += t[k];
        have += s[k][0] * s[k][0] + s[k][1] * s[k][1];
      }
    }
  }
  if (want > 0 && have > 0) {
    double gain = std::sqrt(want / have);
    for (double& v : y) v *= gain;
  }
}

}  // namespace

double WindowPower(int hop) { return SumSquares(Window(hop)); }

std::vector<double> StftPower(const double* y, int length, int hop,
                              int num_frames, int fft_size) {
  auto w = Window(hop);
  int bins = fft_size / 2 + 1;
  std::vector<double> power(static_cast<size_t>(num_frames) * bins);
  FrameFft fft(fft_size);
  for (int i = 0; i < num_frames; ++i) {
    fft.Forward(y, length, i, hop, w);
    fft.Power(power.data() + static_cast<size_t>(i) * bins, bins);
  }
  return power;
}

void NoiseRatio(const double* harmonic, const double* noise, int length,
                int hop, int num_frames, int fft_size, int width,
                const double* f0, double f0_floor, double* ap) {
  const int bins = fft_size / 2 + 1;
  auto w = Window(hop);
  FrameFft fft(fft_size);
  std::vector<double> ph(bins), scratch;
  for (int i = 0; i < num_frames; ++i) {
    double* row = ap + static_cast<size_t>(i) * bins;
    if (f0[i] <= f0_floor) {
      std::fill_n(row, bins, 1 - 1e-3);
      continue;
    }
    fft.Forward(harmonic, length, i, hop, w);
    fft.Power(ph.data(), bins);
    SmoothRow(ph.data(), bins, width, scratch);
    fft.Forward(noise, length, i, hop, w);
    fft.Power(row, bins);
    SmoothRow(row, bins, width, scratch);
    for (int k = 0; k < bins; ++k) {
      double ratio = row[k] / (ph[k] + row[k] + 1e-20);
      row[k] = std::clamp(ratio, 1e-3, 1 - 1e-3);
    }
  }
}

void SmoothFreq(std::vector<double>& power, int bins, int width) {
  if (width <= 1 || bins <= 0) return;
  std::vector<double> scratch;
  size_t frames = power.size() / bins;
  for (size_t i = 0; i < frames; ++i) {
    SmoothRow(power.data() + i * bins, bins, width, scratch);
  }
}

std::vector<double> ContinuousNoise(const double* target, int num_frames,
                                    int hop, int length, const double* alpha,
                                    uint64_t seed, int fft_size) {
  int bins = fft_size / 2 + 1;
  auto w = Window(hop);
  double expected = SumSquares(w);
  double log_expected = std::log(expected);

  // Box-Muller on a fixed engine, so the noise doesn't depend on the standard
  // library's normal_distribution.
  std::mt19937_64 engine(seed);
  auto uniform = [&engine]() {  // (0, 1)
    return ((engine() >> 11) + 0.5) * (1.0 / 9007199254740992.0);
  };
  std::vector<double> excitation(length);
  for (int i = 0; i < length; i += 2) {
    double r = std::sqrt(-2 * std::log(uniform()));
    double theta = 2 * kPi * uniform();
    excitation[i] = r * std::cos(theta);
    if (i + 1 < length) {
      excitation[i + 1] = r * std::sin(theta);
    }
  }

  constexpr int kFade = 16;
  std::vector<double> fade(fft_size, 1.0);
  for (int j = 0; j < kFade; ++j) {
    fade[j] = static_cast<double>(j) / kFade;
    fade[fft_size - 1 - j] = 1 - static_cast<double>(kFade - 1 - j) / kFade;
  }

  std::vector<double> y(length);
  std::vector<double> measured(bins), scratch;
  FrameFft fft(fft_size);
  for (int i = 0; i < num_frames; ++i) {
    fft_complex* s = fft.Forward(excitation.data(), length, i, hop, w);
    double a = alpha[i];
    if (a > 0) {
      fft.Power(measured.data(), bins);
      SmoothRow(measured.data(), bins, 3, scratch);
    }
    const double* t = target + static_cast<size_t>(i) * bins;
    for (int k = 0; k < bins; ++k) {
      double reference =
          a >= 1   ? measured[k] + 1e-12
          : a <= 0 ? expected
                   : std::exp(a * std::log(measured[k] + 1e-12) +
                              (1 - a) * log_expected);
      double g = std::sqrt(t[k] / (reference + 1e-12));
      s[k][0] *= g;
      s[k][1] *= g;
    }
    s[0][1] = 0;
    s[bins - 1][1] = 0;
    fft.Inverse();
    // Clip overlap-add to the retained signal, in the same frame order.
    const auto& time = fft.time();
    const int lo = i * hop - fft_size / 2;
    const int end = std::min(fft_size, length - lo);
    for (int j = std::max(0, -lo); j < end; ++j) {
      y[lo + j] += time[j] / fft_size * fade[j];
    }
  }
  Relevel(y, target, num_frames, hop, bins, w, fft);
  return y;
}

}  // namespace worldline
