#include "worldline.h"

#include <algorithm>
#include <cmath>
#include <memory>
#include <vector>

#include "world/cheaptrick.h"
#include "world/codec.h"
#include "world/d4c.h"
#include "world/dio.h"
#include "world/synthesis.h"
#include "worldline/f0/dio_estimator.h"
#include "worldline/f0/f0_estimator.h"
#include "worldline/f0/harvest_estimator.h"
#include "worldline/f0/pyin_estimator.h"
#include "worldline/model/continuous_noise.h"
#include "worldline/model/effects.h"

// WORLD takes row pointers; the samples themselves remain in contiguous storage.
static std::vector<double*> Rows(double* data, int length, int width) {
  std::vector<double*> rows(length);
  for (int i = 0; i < length; ++i) {
    rows[i] = data + static_cast<size_t>(i) * width;
  }
  return rows;
}

DLL_API int F0FrameCount(int length, int fs, double frame_period, int method) {
  if (length <= 0) {
    return 0;
  }
  // DIO, Harvest and the -1 placeholder all use the WORLD frame grid.
  int count = GetSamplesForDIO(fs, length, frame_period);
  if (method == 2) {
    // pyin steps by round(fs * frame_period / 1000) samples, which the rounding
    // can make slightly shorter than frame_period.
    int nhop =
        std::max(1, static_cast<int>(std::lround(fs * frame_period / 1000.0)));
    count = std::max(count, length / nhop);
  }
  return count;
}

DLL_API int F0(const float* samples, int length, int fs, double frame_period,
               int method, double* f0_out) {
  if (length <= 0 || samples == nullptr || f0_out == nullptr) {
    return 0;
  }
  // Clamp to the count the caller sized its buffer with, so that a disagreement
  // between the two exports cannot write past the end of it.
  int capacity = F0FrameCount(length, fs, frame_period, method);
  // -1 asks for the frame count only: the caller fills the silent contour in.
  if (method == -1) {
    std::fill(f0_out, f0_out + capacity, 0);
    return capacity;
  }
  std::unique_ptr<worldline::F0Estimator> estimator;
  switch (method) {
    case 1:
      estimator = std::make_unique<worldline::HarvestEstimator>();
      break;
    case 2:
      estimator = std::make_unique<worldline::PyinEstimator>();
      break;
    default:
      estimator = std::make_unique<worldline::DioEstimator>();
      break;
  }
  std::vector<double> samples_vec(samples, samples + length);
  std::vector<double> f0_vec;
  std::vector<double> ts_vec;
  estimator->Estimate(samples_vec, fs, frame_period, &f0_vec, &ts_vec);
  int f0_length = std::min(capacity, static_cast<int>(f0_vec.size()));
  std::copy_n(f0_vec.begin(), f0_length, f0_out);
  std::fill(f0_out + f0_length, f0_out + capacity, 0);
  return f0_length;
}

DLL_API void DecodeMgc(int f0_length, double* mgc, int mgc_size, int fft_size,
                       int fs, double* spectrogram) {
  auto input = Rows(mgc, f0_length, mgc_size);
  auto output = Rows(spectrogram, f0_length, fft_size / 2 + 1);
  DecodeSpectralEnvelope(input.data(), f0_length, fs, fft_size, mgc_size,
                         output.data());
}

DLL_API void DecodeBap(int f0_length, double* bap, int fft_size, int fs,
                       double* aperiodicity) {
  auto input = Rows(bap, f0_length, GetNumberOfAperiodicities(fs));
  auto output = Rows(aperiodicity, f0_length, fft_size / 2 + 1);
  DecodeAperiodicity(input.data(), f0_length, fs, fft_size, output.data());
}

void InitAnalysisConfig(AnalysisConfig* config, int fs, int hop_size,
                        int fft_size) {
  config->fs = fs;
  config->hop_size = hop_size;
  config->fft_size = fft_size;
  config->f0_floor = (float)GetF0FloorForCheapTrick(fs, fft_size);
  config->frame_ms = static_cast<double>(config->hop_size) * 1000.0 /
                     static_cast<double>(config->fs);
}

static void CheapTrickF0In(const AnalysisConfig* config,
                           std::vector<double>& samples,
                           const std::vector<double>& ts, double* f0_in,
                           int num_frames, double* sp_out) {
  auto sp = Rows(sp_out, num_frames, config->fft_size / 2 + 1);
  CheapTrickOption ct_option;
  InitializeCheapTrickOption(config->fs, &ct_option);
  ct_option.f0_floor = config->f0_floor;
  ct_option.fft_size = config->fft_size;
  CheapTrick(samples.data(), samples.size(), config->fs, ts.data(), f0_in,
             num_frames, &ct_option, sp.data());
}

DLL_API void WorldAnalysisF0In(const AnalysisConfig* config, float* samples,
                               int num_samples, double* f0_in, int num_frames,
                               double* sp_env_out, double* ap_out) {
  std::vector<double> x(samples, samples + num_samples);
  std::vector<double> ts(num_frames);
  for (int i = 0; i < num_frames; ++i) {
    ts[i] = i * config->frame_ms / 1000.0;
  }
  CheapTrickF0In(config, x, ts, f0_in, num_frames, sp_env_out);
  auto ap = Rows(ap_out, num_frames, config->fft_size / 2 + 1);
  D4COption d4c_option;
  InitializeD4COption(&d4c_option);
  d4c_option.threshold = 0;
  D4C(x.data(), x.size(), config->fs, ts.data(), f0_in, num_frames,
      config->fft_size, &d4c_option, ap.data());
}

DLL_API int WorldSynthesisSampleCount(int f0_length, double frame_period,
                                      int fs) {
  if (f0_length <= 0) {
    return 0;
  }
  return 1 + static_cast<int>((f0_length - 1) * frame_period / 1000.0 * fs);
}

static double BreathGain(double value) {
  return value > 0.5 ? value * 4 - 1 : value * 2;
}

// The WORLD patch only reads tension coefficients. The neutral spline is
// identically zero in log space, so all neutral frames can use a single row of
// ones. Non-neutral curves still use the full spline and exp at every bin.
static void Synthesize(double* f0, int frames, double** sp, double** ap,
                       int fft_size, double frame_period, int fs, double* y,
                       int y_length, double* gender, double* tension,
                       double* breathiness, double* voicing, bool preserve_sp) {
  const int bins = fft_size / 2 + 1;
  worldline::GenderShift shift;
  std::vector<std::vector<double>> shifted;
  if (preserve_sp) shifted.reserve(frames);
  std::vector<double> neutral(bins, 1.0);
  std::vector<double*> coefficients(frames, neutral.data());
  std::vector<std::vector<double>> curves;
  curves.reserve(frames);
  std::vector<double> bre(frames, 1.0);
  int previous = 0;
  for (int i = 0; i < frames; ++i) {
    const int g = gender ? std::lround((gender[i] - 0.5) * 200) : 0;
    if (g != 0) {
      if (preserve_sp) {
        shifted.emplace_back(sp[i], sp[i] + bins);
        sp[i] = shifted.back().data();
      }
      shift.Apply(sp[i], bins, g);
    }
    const int t = tension ? std::lround((tension[i] - 0.5) * 200) : 0;
    if (t != 0 && f0[i] >= 50) {
      if (i > 0 && t == previous && f0[i] == f0[i - 1]) {
        coefficients[i] = coefficients[i - 1];
      } else {
        curves.push_back(worldline::GetTensionCoefficients(f0[i], fs, t, bins));
        coefficients[i] = curves.back().data();
      }
    }
    previous = t;
    if (breathiness) bre[i] = BreathGain(breathiness[i]);
  }
  std::vector<double> default_voicing;
  if (!voicing) {
    default_voicing.assign(frames, 1.0);
    voicing = default_voicing.data();
  }
  Synthesis(f0, frames, sp, ap, fft_size, frame_period, fs, coefficients.data(),
            bre.data(), voicing, y_length, y);
}

DLL_API int WorldSynthesis(double* const f0, int f0_length,
                           double* const mgc_or_sp, bool is_mgc, int mgc_size,
                           double* const bap_or_ap, bool is_bap, int fft_size,
                           double frame_period, int fs, double* y,
                           double* const gender, double* const tension,
                           double* const breathiness, double* const voicing) {
  if (f0_length <= 0) return 0;
  const int bins = fft_size / 2 + 1;
  const size_t count = static_cast<size_t>(f0_length) * bins;
  std::unique_ptr<double[]> decoded_sp, decoded_ap;
  if (is_mgc) decoded_sp.reset(new double[count]);
  if (is_bap) decoded_ap.reset(new double[count]);
  auto sp = Rows(is_mgc ? decoded_sp.get() : mgc_or_sp, f0_length, bins);
  auto ap = Rows(is_bap ? decoded_ap.get() : bap_or_ap, f0_length, bins);
  if (is_mgc) {
    auto mgc = Rows(mgc_or_sp, f0_length, mgc_size);
    DecodeSpectralEnvelope(mgc.data(), f0_length, fs, fft_size, mgc_size,
                           sp.data());
  }
  if (is_bap) {
    auto bap = Rows(bap_or_ap, f0_length, GetNumberOfAperiodicities(fs));
    DecodeAperiodicity(bap.data(), f0_length, fs, fft_size, ap.data());
  }
  int y_length = WorldSynthesisSampleCount(f0_length, frame_period, fs);
  Synthesize(f0, f0_length, sp.data(), ap.data(), fft_size, frame_period, fs, y,
             y_length, gender, tension, breathiness, voicing, false);
  return y_length;
}

DLL_API void HnAnalysisF0In(const AnalysisConfig* config, const float* samples,
                            const float* harmonic, int num_samples,
                            double* f0_in, int num_frames, double* sp_env_out,
                            double* sp_harmonic_out, double* ap_out) {
  std::vector<double> x(samples, samples + num_samples);
  std::vector<double> h(harmonic, harmonic + num_samples);
  std::vector<double> ts(num_frames);
  for (int i = 0; i < num_frames; ++i) {
    ts[i] = i * config->frame_ms / 1000.0;
  }
  CheapTrickF0In(config, x, ts, f0_in, num_frames, sp_env_out);
  CheapTrickF0In(config, h, ts, f0_in, num_frames, sp_harmonic_out);
  // The full waveform is no longer needed. Reuse its buffer for the noise.
  for (int i = 0; i < num_samples; ++i) x[i] -= h[i];
  int width = static_cast<int>(std::lround(
      400.0 / (static_cast<double>(config->fs) / config->fft_size)));
  worldline::NoiseRatio(h.data(), x.data(), num_samples, config->hop_size,
                        num_frames, config->fft_size, width, f0_in,
                        config->f0_floor, ap_out);
}

DLL_API int WorldSynthesisContinuousNoise(
    double* const f0, int f0_length, double* const sp,
    double* const harmonic_sp, double* const ap, double* const stretch,
    int fft_size, int hop_size, int fs, uint64_t seed, double* y,
    double* const gender, double* const tension, double* const breathiness,
    double* const voicing) {
  if (f0_length <= 0) return 0;
  int sp_size = fft_size / 2 + 1;
  size_t count = static_cast<size_t>(f0_length) * sp_size;
  double frame_period = hop_size * 1000.0 / fs;
  int y_length = WorldSynthesisSampleCount(f0_length, frame_period, fs);

  // WORLD reads the same zero-ap row for all periodic frames. Copy only the
  // harmonic rows which need a gender shift. Write the periodic half into y.
  {
    auto rows = Rows(harmonic_sp, f0_length, sp_size);
    std::vector<double> zero_ap(sp_size, 0.0);
    std::vector<double*> periodic_ap(f0_length, zero_ap.data());
    std::vector<double> no_breath(f0_length, 0.0);
    std::fill_n(y, y_length, 0.0);
    Synthesize(f0, f0_length, rows.data(), periodic_ap.data(), fft_size,
               frame_period, fs, y, y_length, gender, tension, no_breath.data(),
               voicing, true);
  }

  const double f0_floor = GetF0FloorForCheapTrick(fs, fft_size);
  const double window_power = worldline::WindowPower(hop_size);
  std::vector<double> target(sp, sp + count);
  std::vector<double> alpha(f0_length);
  worldline::GenderShift shift;
  for (int i = 0; i < f0_length; ++i) {
    size_t offset = static_cast<size_t>(i) * sp_size;
    double* row = target.data() + offset;
    shift.Apply(row, sp_size, std::lround((gender[i] - 0.5) * 200));
    const double gain = BreathGain(breathiness[i]);
    // Below f0 CheapTrick is flat at the first harmonic's level. Apply the
    // -60 dB floor here rather than copying and editing the whole ap matrix.
    const int below = f0[i] > f0_floor
        ? std::min(sp_size, static_cast<int>(std::ceil(f0[i] * fft_size / fs)))
        : 0;
    for (int k = 0; k < sp_size; ++k) {
      double ratio = k < below ? 1e-3 : ap[offset + k];
      row[k] *= ratio * window_power * gain * gain;
    }
    alpha[i] = std::clamp(2.0 - stretch[i], 0.0, 1.0);
  }
  auto noise = worldline::ContinuousNoise(target.data(), f0_length, hop_size,
                                          y_length, alpha.data(), seed, fft_size);
  for (int i = 0; i < y_length; ++i) y[i] += noise[i];
  return y_length;
}
