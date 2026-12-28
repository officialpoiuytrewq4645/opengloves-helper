//Shared state for host -> glove commands (see commands.ino).
//Lines from the host starting with 'Z' are commands, e.g. "ZInfo", "ZRaw 1". Replies start with "Z:" so the
//helper/driver never mistake them for finger data. Everything else is force feedback / haptics.


#define FIRMWARE_VERSION "4.3.2-helper"
#define COMMAND_BUFFER_SIZE 224 //raw packets with turn counts are ~190 chars

volatile bool rawMode = false;          //send raw sensor readings instead of processed finger positions
volatile bool commandReset = false;     //host asked to reset finger limits + rotation counts (same as holding calib)
volatile bool commandCalibrate = false; //host asked to restart the calibration sweep

char commandReply[COMMAND_BUFFER_SIZE] = ""; //sent by the main loop on its next pass

//latest raw readings, captured inside getFingerPositions() (so raw mode costs no extra mux reads)
int lastSinRaw[5] = {0,0,0,0,0};
int lastCosRaw[5] = {0,0,0,0,0};
int lastSplayRaw[5] = {0,0,0,0,0};
//the firmware's own multi-turn count in hundredths of a turn. It samples ~1000x/s, so it can follow fast fists;
//raw packets (~60/s) alone can't - the magnet can turn more than half a turn between packets.
int lastTotalCentiTurns[5] = {0,0,0,0,0};

//---- app calibration (pushed from the helper with ZCircle / ZCurl / ZSplay, saved with ZSaveCal) ----
//Lets the glove produce the helper's calibrated values itself, so raw mode isn't needed (and it works over BT).
#define HOSTCAL_OFF 0    //finger uses the firmware's own calibration
#define HOSTCAL_GAP 1    //finger turns less than a full turn: angle measured from the unused gap
#define HOSTCAL_TURNS 2  //finger turns a full turn or more: uses the turn counter (zeroed with an open hand)

struct HostCalibration {
  int sinMin[5], sinMax[5], cosMin[5], cosMax[5]; //sensor circle per finger
  int8_t curlMode[5];
  float wrapAngle[5];   //radians: middle of the unused gap (gap mode)
  float curlOpen[5];    //turns: the 0% point
  float curlClosed[5];  //turns: the 100% point (below open simply reads the other way)
  int8_t splaySet[5];
  int splayMin[5], splayMax[5], splayCenter[5]; //raw splay sensor values (unflipped)
};
HostCalibration hostCal = {};

int hostZeroTurns[5] = {0,0,0,0,0};
bool hostZeroPending[5] = {true,true,true,true,true}; //turns mode: assume an open hand at the next sample
double lastTotalAngle[5] = {0,0,0,0,0};  //unwrapped angle from sinCosMix (radians)
float lastCircleRadius[5] = {1,1,1,1,1}; //1 = on the sensor circle; far off it = electrical glitch
float lastHostTurns[5] = {0,0,0,0,0};
bool lastHostTurnsValid[5] = {false,false,false,false,false};

//What the sensor task publishes after each complete scan. The send loop copies this (a few microseconds under
//the lock) instead of waiting for a scan to finish, so sending and sampling never pace each other.
struct SensorSnapshot {
  int fingerPos[10];
  int sinRaw[5], cosRaw[5], splayRaw[5], centiTurns[5];
};
SensorSnapshot publishedSnapshot = {};

//per-scan noise of every raw reading (sin, cos, splay per finger), reported and reset by ZNoise
double noiseSum[15] = {0};
double noiseSumSquares[15] = {0};
volatile unsigned long noiseSampleCount = 0;
volatile bool noiseResetRequested = false;
//same, for sin/cos after the firmware's median filter (INTERFILTER) and after a plain 5-scan average: ZNoise f / ZNoise a
int lastSinFiltered[5] = {0}, lastCosFiltered[5] = {0};
int lastSplayFiltered[5] = {0}; //median of the last 5 splay readings (raw mode)
int splayHistory[5][5] = {{0}};
int sinHistory[5][5] = {{0}}, cosHistory[5][5] = {{0}};
int historyIndex = 0;
double filteredSum[2][10] = {{0}}, filteredSumSquares[2][10] = {{0}};

//supply reference (USING_SUPPLY_REFERENCE): current and normal level, and the correction applied this scan
volatile bool supplyReferenceEnabled = true;
volatile bool supplyReferenceConnected = false; //re-checked about once a second
int supplyReferenceCheck[2] = {0, 0};
float supplyReferenceNow = 0;
float supplyReferenceNormal = 0;
float supplyCorrection = 1.0f; //every sensor reading is multiplied by this

//minimum ms between finger packets (ZRate). BLE could send ~500/s, but radio activity puts spikes on the sensor
//readings; measured (raw / after the 5-scan median): 100/s 30/25 counts, 50/s 26/8, idle 21/4. USB is already
//limited by the baud rate. Set in setup() (COMMUNICATION isn't defined yet where this header is included).
#define RADIO_PACKET_INTERVAL_MS 20
volatile int packetIntervalMs = 0;

//TEMP noise experiments (ZExp <bits>): 1 = don't send packets, 2 = don't read buttons, 4 = slow main loop (20 ms)
volatile int experimentFlags = 0;

//scan timing, reported by ZStats
volatile unsigned long scanCount = 0;
volatile unsigned long scanMicrosTotal = 0;
volatile unsigned long scanMicrosMax = 0;

//haptic vibration motor state (only driven when USING_HAPTIC_MOTOR)
unsigned long hapticStopMillis = 0;
