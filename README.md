# Audiobook Chapter Studio

### A case study in human-led, AI-assisted software development

**Version:** 1.0.0 — Working Baseline  
**Developer and Project Lead:** Jason Quinn  
**AI Engineering Assistant:** ChatGPT  
**Initial Development:** December 25–26, 2026  
**Platform:** Windows  
**Technology:** C#, .NET 9, Windows Forms, FFmpeg

---

## Overview

Audiobook Chapter Studio is a Windows application for splitting chaptered
M4B audiobooks into individual audio files while preserving chapter
information, book organization, and metadata.

The application originated from a personal requirement to convert a
multi-book audiobook collection into independently playable MP3 chapters.

Beyond its practical functionality, this repository serves as a case study
in AI-assisted software engineering, demonstrating how an experienced
human project lead can direct an AI engineering assistant through
requirements definition, implementation, integration, troubleshooting,
architectural refinement, and acceptance testing.

The initial working application was developed over approximately two
calendar days of iterative collaboration.

---

## Project Objectives

The principal objectives were to:

- Extract individual chapters from M4B audiobook files.
- Preserve chapter titles, track numbers, and audiobook metadata.
- Support audiobook collections containing multiple books.
- Organize output files into individual book directories.
- Restart track numbering at the beginning of each book.
- Support both lossless M4B stream copying and MP3 conversion.
- Correctly decode xHE-AAC audio.
- Detect incomplete or unsuccessful conversions.
- Resume interrupted operations without unnecessarily regenerating files.
- Provide a straightforward Windows graphical user interface.

An additional objective emerged during development: to solve the technical
problems encountered during implementation rather than accept incomplete
or unreliable output as an unavoidable limitation.

---

## Human-Led, AI-Assisted Development

### Development Model

This project deliberately maintained a distinction between engineering
management and engineering execution.

I served as the product owner and engineering lead, with ChatGPT operating
as an engineering subordinate under my direction.

ChatGPT was responsible for proposing and implementing technical solutions,
but I retained authority over requirements, architectural decisions,
acceptance criteria, and approval of changes.

This was not a fully autonomous software generation exercise.

The application was developed through an iterative, supervised process
in which proposals were evaluated, implemented, tested, and refined.

### Human Responsibilities

My responsibilities included:

#### Product Management

- Identifying the original operational requirement.
- Defining the application's intended functionality and scope.
- Establishing priorities and acceptance criteria.
- Evaluating user interface behavior.
- Identifying missing functionality during testing.
- Approving proposed changes before major implementation work.
- Determining when the application was suitable for a working baseline.

#### Engineering Management

- Evaluating alternative technical approaches.
- Making decisions regarding tools and dependencies.
- Directing troubleshooting and investigation.
- Rejecting solutions that did not meet functional or integrity requirements.
- Balancing implementation complexity, processing time, and storage usage.
- Managing the transition from temporary workarounds to a more appropriate
  technical architecture.

#### Technical Integration

- Installing and configuring the development environment.
- Building a custom FFmpeg executable with the required decoder support.
- Resolving build and dependency issues with AI assistance.
- Integrating the generated C# source code into Visual Studio.
- Compiling and executing the application.
- Performing diagnostic tests using PowerShell.
- Providing actual runtime results and error logs to ChatGPT.

#### Quality Assurance

- Verifying the application's behavior against requirements.
- Testing interrupted processing and recovery.
- Testing safeguards against overwriting existing files.
- Verifying chapter numbering and directory organization.
- Comparing expected and actual audio durations.
- Testing cancellation, progress reporting, and log management.
- Reviewing the results of a complete 433-track conversion.

### AI Engineering Responsibilities

ChatGPT's contributions included:

- Generating the initial PowerShell scripts.
- Proposing the Windows application architecture.
- Generating the C# and Windows Forms implementation.
- Producing diagnostic commands and test scripts.
- Researching relevant audio compression and decoder behavior.
- Assisting with the custom FFmpeg build.
- Analyzing compiler errors and runtime logs.
- Proposing alternative decoder recovery strategies.
- Implementing approved architectural changes.
- Implementing output validation and recovery safeguards.
- Implementing user interface improvements.
- Assisting with technical documentation and test-result interpretation.

All source code was supplied through the conversation and manually
integrated by me.

ChatGPT did not directly access my computer, modify the local project,
execute the application, or independently verify local runtime results.

This separation ensured that proposed solutions were subject to human
review and actual execution before being accepted.

---

## Development History

### Phase 1 — Requirements and PowerShell Prototypes

The project began with a requirement to split a chaptered M4B audiobook
into individual files.

Initial PowerShell scripts implemented:

- Chapter discovery using FFprobe.
- Chapter extraction using FFmpeg.
- Chapter-based filename generation.
- Metadata preservation.
- Multi-book collection detection.
- Independent track numbering within each book.

These scripts established the functional requirements and demonstrated
that the audiobook's embedded chapter metadata could be used to organize
the resulting files.

### Phase 2 — Windows Application

The successful portions of the scripting workflow were incorporated into
a C# Windows Forms application.

The graphical interface provided:

- Input audiobook selection.
- Output directory selection.
- Conversion method selection.
- MP3 bitrate selection.
- Automatic and manual book boundary configuration.
- Metadata restoration.
- Preview and processing modes.
- Progress reporting and cancellation.

The objective was to replace a sequence of manually executed commands
with a repeatable, user-friendly application.

### Phase 3 — Decoder Compatibility Investigation

The source audiobook used xHE-AAC compression.

The initially available FFmpeg build could read the audiobook's metadata
and copy compressed audio packets, but it could not reliably decode the
audio for MP3 conversion.

VLC was investigated as an alternative decoder.

Although VLC generated MP3 files, duration verification revealed missing
audio. The apparent success of the conversion was therefore rejected.

An independent conversion using foobar2000 provided evidence that the
audio could be decoded correctly.

A custom FFmpeg build incorporating the Fraunhofer FDK AAC decoder and
LAME MP3 encoder was subsequently compiled using MSYS2.

This enabled successful decoding and encoding of most of the source
audiobook.

### Phase 4 — Recovery and Output Integrity

During an extended conversion, the FDK AAC decoder encountered errors
when initialized at certain chapter boundaries.

The application was enhanced to support:

- Strict decoder error detection.
- Duration verification.
- Metadata verification.
- Validation of existing MP3 files.
- Resume functionality.
- Protection against unintended overwriting.
- Retention of temporary recovery files.

An initial recovery strategy used decoder preroll, beginning decoding
at an earlier chapter boundary before discarding the unwanted audio.

This strategy recovered individual chapters but became increasingly
inefficient when multiple consecutive chapter boundaries could not be
decoded independently.

### Phase 5 — Architectural Improvement

The most significant technical improvement resulted from a question I
raised during the investigation:

> Would it be possible to identify reference frames and discard the
> preceding input rather than repeatedly decode from earlier chapters?

The question arose from recognizing that compressed audio can require
previously established decoder state.

Rather than continuing to expand an arbitrary chapter-based retry
window, I directed the investigation toward identifying actual decoder
access points within the compressed audio stream.

ChatGPT researched the xHE-AAC/USAC bitstream structure and identified
the USAC independency flag as a potentially useful mechanism.

Diagnostic scripts demonstrated that:

- Container-level packet flags were insufficient to identify reliable
  decoder initialization points in the test audiobook.
- The underlying compressed audio packets contained a repeating
  independency-flag pattern.
- Candidate access points could be identified by inspecting packet data.
- FFprobe could locate the corresponding packet positions.
- FFmpeg could successfully initialize the FDK decoder at verified
  access points immediately preceding problematic chapters.

This enabled the replacement of chapter-based adaptive preroll with
USAC access-point-aware seeking.

The resulting approach reduced the required preroll from potentially
more than an hour of audio to less than one second in every chapter
processed during the final conversion run.

### Phase 6 — Usability and Acceptance Testing

Following successful conversion testing, the application was refined
through additional usability feedback.

Enhancements included:

- Preview summaries describing the expected processing outcome.
- Clear completion indicators.
- Correct handling of the progress bar after errors and cancellation.
- Improved status message display.
- Concise error dialogs with detailed diagnostic logging.
- Timestamped log sections.
- Saving processing logs to files.
- Clearing logs with confirmation.

These improvements were driven by observations made while using and
testing the application, rather than being specified entirely in advance.

---

## Technical Architecture

### Technology Stack

| Component | Technology |
|---|---|
| Application language | C# |
| Application framework | .NET 9 |
| User interface | Windows Forms |
| Development environment | Visual Studio |
| Media inspection | FFprobe |
| Media processing | FFmpeg |
| xHE-AAC decoder | Fraunhofer FDK AAC |
| MP3 encoder | LAME |
| Custom FFmpeg build environment | MSYS2 UCRT64 |
| Diagnostic scripting | PowerShell |
| Development assistance | ChatGPT |

### Application Structure

| Source file | Responsibility |
|---|---|
| `Program.cs` | Application initialization |
| `MainForm.cs` | User interface, settings, progress, logging, and cancellation |
| `AudioWorkflow.cs` | Audio processing, chapter planning, metadata, validation, and decoder recovery |

The user interface and audio-processing workflow are separated so that
media processing logic does not need to be embedded directly in the
Windows Forms event handlers.

### Chapter Processing Workflow

```mermaid
flowchart TD
    A[Select input audiobook] --> B[Read embedded metadata]
    B --> C[Build chapter and output plan]
    C --> D{Preview only?}

    D -- Yes --> E[Display expected processing outcome]

    D -- No --> F[Validate existing output files]
    F --> G{Existing file verified?}

    G -- Yes --> H[Skip existing file]
    G -- No or missing --> I{Audio processing method}

    I -- Stream copy --> J[Extract compressed audio]
    I -- Standard MP3 conversion --> K[Decode and encode chapter]
    I -- xHE-AAC --> L[Discover USAC access point]

    L --> M[Verify packet position]
    M --> N[Decode with short preroll]
    N --> O[Encode target chapter]

    J --> P[Validate output]
    K --> P
    O --> P

    P --> Q{Validation successful?}
    Q -- Yes --> R[Save completed output]
    Q -- No --> S[Stop and retain recovery information]

    H --> T[Next chapter]
    R --> T
```

---

## USAC Access-Point-Aware Seeking

A chapter boundary specifies where a chapter starts in the audiobook's
timeline. It does not necessarily specify where a decoder can initialize
successfully.

The application addresses this distinction for xHE-AAC audio by:

1. Examining the audio packets immediately preceding the chapter.
2. Inspecting the USAC independency flag within candidate packet data.
3. Selecting a preceding candidate decoder access point.
4. Verifying the packet position using FFprobe.
5. Initializing the decoder at the selected position.
6. Decoding and discarding the short preceding audio interval.
7. Encoding only the requested chapter into MP3.

The search initially covers five seconds of preceding audio.

If necessary, the search expands to additional preceding intervals.
Alternative access points and fallback decoding strategies are available
when the initial access point cannot be used successfully.

The implementation retains strict decoder error checking and output
validation rather than silently accepting unsuccessful conversions.

This approach avoids the need to decode entire preceding chapters or
create a large intermediate lossless audio file during normal operation.

---

## Application Features

### Audio Processing

- M4B-to-MP3 chapter conversion.
- FDK AAC decoding for compatible AAC audio.
- Native FFmpeg decoding.
- Lossless compressed-audio stream copying into M4B files.
- Configurable MP3 bitrate.
- Automatic detection of multi-book collections.
- Manual book starting entries and book titles.
- Independent track numbering within each book.

### Metadata

- Preservation of supported source metadata.
- Individual chapter titles.
- Per-book album titles.
- Track numbers and track totals.
- Author and album artist information.
- Narrator/composer information when present in the source metadata.
- Metadata restoration from corresponding M4B chapter files.
- ID3 metadata for MP3 output.

Not every M4B metadata atom has a direct equivalent in MP3 metadata.
Available metadata preservation depends on format compatibility.

### Reliability

- Preview mode.
- Existing file protection.
- Explicit overwrite confirmation.
- Resume interrupted processing.
- Existing MP3 decoding integrity checks.
- Codec verification.
- Duration verification.
- Bitrate verification for applicable MP3 conversions.
- Required metadata verification.
- Strict FFmpeg error handling.
- Cancellation support.
- Temporary recovery file retention following processing failures.

### User Interface

- Graphical input and output selection.
- FFmpeg installation directory selection.
- Processing progress indicator.
- Status messages.
- Detailed processing log.
- Preview outcome summary.
- Save Log functionality.
- Clear Log with confirmation.
- Timestamped operation history.

---

## Validation Results

The primary integration test used a three-book xHE-AAC audiobook collection
containing approximately 54 hours and 41 minutes of audio.

### Complete Collection

| Book | Tracks |
|---|---:|
| Book 1 | 115 |
| Book 2 | 146 |
| Book 3 | 172 |
| **Total** | **433** |

All 433 expected output tracks were successfully generated or verified
across the development and recovery runs.

### Final Access-Point-Aware Conversion Run

| Measurement | Result |
|---|---:|
| Total expected output tracks | 433 |
| Previously generated tracks validated and skipped | 389 |
| Newly converted tracks | 44 |
| Successful first access-point attempts | 44 |
| Decoder retries required | 0 |
| Fallback conversions required | 0 |
| Minimum decoder preroll | 0.406 ms |
| Average decoder preroll | 421 ms |
| Maximum decoder preroll | 888 ms |
| Maximum duration discrepancy among newly converted tracks | 32 ms |
| Final operation result | Successful |

These results were obtained from actual application execution and saved
processing logs, not simulated or generated test data.

The previously problematic chapter that exhausted the adaptive
chapter-based retry strategy was successfully converted after
automatically discovering an access point requiring approximately
0.387 seconds of preroll.

These measurements apply to the tested audiobook and decoder
configuration. They do not establish universal performance or
compatibility across all audiobook files.

### Verified Application Behavior

| Test | Result |
|---|---|
| Automatic multi-book detection | Passed |
| Chapter filename generation | Passed |
| Independent book track numbering | Passed |
| FDK decoder availability detection | Passed |
| USAC access-point discovery | Passed |
| Packet seek verification | Passed |
| Recovery of previously failed chapters | Passed |
| Duration validation | Passed |
| Required metadata validation | Passed |
| Existing output protection | Passed |
| Resume processing | Passed |
| Preview completion summary | Passed |
| Cancellation | Passed |
| Progress indicator reset after cancellation | Passed |
| Status message display | Passed |
| Save Log | Passed |
| Clear Log | Passed |
| Complete 433-track conversion | Passed |

### Outstanding Validation

The following areas require additional testing:

- Detailed audio alignment and chapter-boundary listening checks.
- Additional audiobook titles and encoding profiles.
- Malformed and incomplete chapter metadata.
- Additional combinations of overwrite and resume settings.
- Unusual sample rates and channel configurations.
- Compatibility across other FFmpeg builds.
- Automated regression testing.

Duration, metadata, and decoding integrity validation do not independently
prove that an output file contains the exact intended audio content.

Version 1.0.0 represents a working development baseline rather than a
claim of exhaustive production readiness.

---

## Building the Application

### Requirements

- Windows.
- .NET 9 SDK.
- Visual Studio or an equivalent .NET development environment.
- FFmpeg and FFprobe executables.
- An FDK AAC-enabled FFmpeg build for the tested xHE-AAC workflow.

### Build from Source

Clone the repository and open the project in Visual Studio.

Alternatively, from the application project directory:

```powershell
dotnet build
```

Run the application:

```powershell
dotnet run
```

### FFmpeg Configuration

Audiobook Chapter Studio invokes externally installed FFmpeg and FFprobe
executables.

Select the directory containing these executables in the application's
**FFmpeg bin directory** field.

If the field is left blank, the application attempts to locate the
executables through the application's directory and the system PATH.

To verify availability of the required decoder:

```powershell
ffmpeg -hide_banner -decoders |
    Select-String "libfdk_aac"
```

To verify availability of the MP3 encoder:

```powershell
ffmpeg -hide_banner -encoders |
    Select-String "libmp3lame"
```

The development and integration testing used a locally compiled
FFmpeg 9.1 build incorporating the Fraunhofer FDK AAC decoder and
the LAME MP3 encoder.

---

## Third-Party Dependencies and Redistribution

The application uses FFmpeg and FFprobe as external executables.

The custom FFmpeg build used during development was configured with
`--enable-nonfree`. FFmpeg's licensing documentation identifies binaries
built with this option as unredistributable.

Accordingly, the custom FFmpeg executables are not intended to be
included in this repository or distributed with the application.

Users must obtain or build an appropriate FFmpeg installation separately.

Third-party components remain subject to their respective licenses.

References:

- [FFmpeg](https://ffmpeg.org/)
- [FFmpeg License and Legal Considerations](https://ffmpeg.org/legal.html)
- [FFmpeg Licensing Documentation](https://github.com/FFmpeg/FFmpeg/blob/master/LICENSE.md)
- [Fraunhofer FDK AAC](https://github.com/mstorsjo/fdk-aac)
- [LAME MP3 Encoder](https://lame.sourceforge.io/)
- [MSYS2](https://www.msys2.org/)

This project is intended for processing audio files that the user is
authorized to access and convert.

It does not implement DRM removal.

---

## Lessons Learned

### AI-generated code still requires engineering management

Generating working source code is only one part of developing software.

Requirements, priorities, technical decisions, testing, integration, and
acceptance remain necessary regardless of whether source code is written
manually or generated with AI assistance.

### Successful execution does not necessarily mean correct output

The initial VLC conversion produced MP3 files, but the resulting audio
durations revealed missing content.

Without explicit acceptance criteria and independent validation, an
apparently successful implementation could have been accepted despite
producing defective results.

### Understanding the problem matters more than generating additional code

The adaptive preroll mechanism was a reasonable initial workaround.

However, continuing to extend the retry window would have addressed the
symptoms rather than the underlying decoder initialization problem.

Recognizing the significance of independent compressed frames and
redirecting the investigation toward decoder access points produced a
simpler and more effective architectural solution.

### Human technical judgment remains valuable

ChatGPT generated implementation proposals and technical explanations,
but the development process benefited from my experience in recognizing
patterns, questioning assumptions, evaluating alternatives, and directing
the investigation.

The most effective collaboration occurred when neither party's initial
proposal was treated as automatically correct.

### AI assistance accelerates iteration

The ability to rapidly generate diagnostic scripts, alternative
implementations, and source code revisions allowed investigation and
implementation to proceed at a pace that would have been difficult to
achieve through traditional individual development alone.

The time savings were not limited to typing code. They also extended to
research, troubleshooting, documentation, and evaluation of technical
alternatives.

---

## Project Status

**Version 1.0.0 — Working Baseline**

The initial application objectives have been achieved in the primary
integration test.

Future development may include:

- Broader audio-format compatibility testing.
- Automated unit and integration tests.
- Persistent application settings.
- Batch processing of multiple audiobook files.
- Additional output formats.
- Installer development.
- Further user interface refinements.
- Additional audio integrity and alignment validation.

---

## Conclusion

Audiobook Chapter Studio demonstrates a development model in which
artificial intelligence serves as an engineering resource within a
human-directed development process.

I defined the product, established the requirements, evaluated technical
approaches, performed integration and testing, and retained authority over
engineering decisions.

ChatGPT performed substantial portions of the implementation, technical
research, diagnostic development, and documentation under that direction.

The resulting application is not simply an example of AI-generated code.
It is an example of software developed through a collaborative engineering
process, with human accountability and AI-assisted execution.

The principal achievement is not that artificial intelligence can write
software. It is that an individual can use artificial intelligence as an
engineering resource to transform a practical requirement into a working,
tested application in a remarkably short period of time.