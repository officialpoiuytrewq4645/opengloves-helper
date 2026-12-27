#include <esp_adc_cal.h>
#include <Preferences.h>
//#include <EEPROM.h>

Preferences prefs;

// Requires RunningMedian library by Rob Tillaart
#if (ENABLE_MEDIAN_FILTER || ((INTERFILTER_MODE != INTERFILTER_NONE) && (FLEXION_MIXING != MIXING_NONE)))
  #include <RunningMedian.h>
#endif

#if ENABLE_MEDIAN_FILTER
  RunningMedian rmSamples[2* NUM_FINGERS] = {
      RunningMedian(MEDIAN_SAMPLES),
      RunningMedian(MEDIAN_SAMPLES),
      RunningMedian(MEDIAN_SAMPLES),
      RunningMedian(MEDIAN_SAMPLES),
      RunningMedian(MEDIAN_SAMPLES),
      RunningMedian(MEDIAN_SAMPLES),
      RunningMedian(MEDIAN_SAMPLES),
      RunningMedian(MEDIAN_SAMPLES),
      RunningMedian(MEDIAN_SAMPLES),
      RunningMedian(MEDIAN_SAMPLES)
  };
#endif

#if ((INTERFILTER_MODE != INTERFILTER_NONE) && (FLEXION_MIXING == MIXING_SINCOS))
  RunningMedian sinSamples[NUM_FINGERS] = {
      RunningMedian(INTERFILTER_SAMPLES),
      RunningMedian(INTERFILTER_SAMPLES),
      RunningMedian(INTERFILTER_SAMPLES),
      RunningMedian(INTERFILTER_SAMPLES),
      RunningMedian(INTERFILTER_SAMPLES)
  };

    RunningMedian cosSamples[NUM_FINGERS] = {
      RunningMedian(INTERFILTER_SAMPLES),
      RunningMedian(INTERFILTER_SAMPLES),
      RunningMedian(INTERFILTER_SAMPLES),
      RunningMedian(INTERFILTER_SAMPLES),
      RunningMedian(INTERFILTER_SAMPLES)
  };
#endif

#define DEFAULT_VREF 1100
esp_adc_cal_characteristics_t *adc_chars;

byte selectPins[] = {PINS_MUX_SELECT};

int maxFingers[2* NUM_FINGERS] = {0,0,0,0,0,0,0,0,0,0};
int minFingers[2* NUM_FINGERS] = {ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX};
int maxTravel[2*NUM_FINGERS] = {ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX};

//splay center: unlike flexion (open/closed = min/max), splay is side-to-side and needs a neutral
//midpoint, set by a tap, rather than min overwriting it like flexion. Until tapped, falls back
//to the midpoint of the calibrated min/max (matching the existing degenerate-range fallback).
int splayCenter[NUM_FINGERS];
bool splayCenterSet[NUM_FINGERS] = {false, false, false, false, false};
#if FLEXION_MIXING == MIXING_SINCOS
  int sinMin[NUM_FINGERS] = {ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX};
  int sinMax[NUM_FINGERS] = {0,0,0,0,0};

  int cosMin[NUM_FINGERS] = {ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX, ANALOG_MAX};
  int cosMax[NUM_FINGERS] = {0,0,0,0,0};

  double previousAngle[NUM_FINGERS] = {0,0,0,0,0};
  bool previousAngleValid[NUM_FINGERS] = {false,false,false,false,false};

  int totalOffset1[NUM_FINGERS] = {0,0,0,0,0};
#endif


bool savedInter = false;
bool savedTravel = false;

bool restPoseCaptureRequested = false;
void requestRestPoseCapture(){
  restPoseCaptureRequested = true;
}

//LucidGloves' default pins put the menu button on GPIO34, which is also the middle finger. A pin that is read as
//analog can't be a button too (it reads 0 = pressed), so the menu button is off when its pin is shared.
bool menuPinIsFree(){
  const int analogPins[] = {
    PIN_THUMB, PIN_INDEX, PIN_MIDDLE, PIN_RING, PIN_PINKY,
    #if FLEXION_MIXING == MIXING_SINCOS
    PIN_THUMB_SECOND, PIN_INDEX_SECOND, PIN_MIDDLE_SECOND, PIN_RING_SECOND, PIN_PINKY_SECOND,
    #endif
    #if USING_SPLAY
    PIN_THUMB_SPLAY, PIN_INDEX_SPLAY, PIN_MIDDLE_SPLAY, PIN_RING_SPLAY, PIN_PINKY_SPLAY,
    #endif
    #if !JOYSTICK_BLANK
    PIN_JOY_X, PIN_JOY_Y,
    #endif
    #if USING_MULTIPLEXER
    MUX_INPUT,
    #endif
  };
  for (int analogPin : analogPins)
    if (analogPin == PIN_MENU_BTN) return false;
  return true;
}

void setupInputs(){
  prefs.begin("LucidGloves");
  //EPROM.begin(0x78 + 1);
  if (isSavedLimits()){
    savedTravel = true;
    loadTravel();
  }
  if (isSavedIntermediate() && FLEXION_MIXING != MIXING_NONE){ // Check to make sure we're even using mixing. If someone had the wrong mixing type set before, this will cause an issue!
    savedInter = true;
    loadIntermediate();
  }

  loadHostCalibration();

  pinMode(PIN_JOY_BTN, INPUT_PULLUP);
  pinMode(PIN_A_BTN, INPUT_PULLUP);
  pinMode(PIN_B_BTN, INPUT_PULLUP);

  //without this, ESP32 core 3.x reads the pin as 0 = always pressed
  if (menuPinIsFree()) pinMode(PIN_MENU_BTN, INPUT_PULLUP);

  #if !TRIGGER_GESTURE
  pinMode(PIN_TRIG_BTN, INPUT_PULLUP);
  #endif

  #if !GRAB_GESTURE
  pinMode(PIN_GRAB_BTN, INPUT_PULLUP);
  #endif

  #if !PINCH_GESTURE
  pinMode(PIN_PNCH_BTN, INPUT_PULLUP);
  #endif

  #if USING_CALIB_PIN
  pinMode(PIN_CALIB, INPUT_PULLUP);
  #endif

  #if USING_MULTIPLEXER
  byte selectPins[] = {PINS_MUX_SELECT};
  //pinMode(MUX_INPUT, INPUT);
  for (int i = 0; i < sizeof(selectPins); i++){
    pinMode(selectPins[i], OUTPUT);
  }
  #endif
}

int analogPinRead(int pin){
  #if USING_MULTIPLEXER
  if (ISMUX(pin)){
    return readMux(UNMUX(pin));
  }
  else{
    return analogRead(pin);
  }
  #else
   return analogRead(pin);
  #endif
}

#if USING_MULTIPLEXER
int readMux(byte pin){
  int numSelectPins = sizeof(selectPins) / sizeof(selectPins[0]);

  for (int i = numSelectPins - 1; i > -1; i--){
    digitalWrite(selectPins[i], (pin & (1 << i)) ? HIGH : LOW);
  }

  delayMicroseconds(MULTIPLEXER_DELAY);
  return analogRead(MUX_INPUT);
}
#endif

#if USING_MULTIPLEXER
//DEBUG: scan every mux channel directly, bypassing sin/cos mixing and calibration entirely.
void debugPrintRawMuxChannels(){
  for (int channel = 0; channel < 16; channel++){
    Serial.print(readMux(channel));
    if (channel < 15) Serial.print(",");
  }
  Serial.println();
}
#endif

int targetSinMin, targetSinMax, targetSinCurrent, targetCosMin, targetCosMax, targetCosCurrent, targetFlexionMin, targetFlexionMax, targetFlexionCurrent, targetMaxTravel, targetProcessed;

//Arduino's map() multiplies in 32-bit and overflows once (x-inMin)*(outMax-outMin) exceeds ~2.1 billion -
//easily hit by multi-rotation flexion values from the rack-and-pinion encoder. Same formula, 64-bit intermediate.
//applies the supply correction to one sensor reading
int corrected(int value){
  if (supplyCorrection == 1.0f) return value;
  int scaled = (int)(value * supplyCorrection + 0.5f);
  return scaled < 0 ? 0 : (scaled > ANALOG_MAX ? ANALOG_MAX : scaled);
}

//once per scan: read the supply reference and work out this scan's correction
void updateSupplyCorrection(){
  #if USING_SUPPLY_REFERENCE && USING_MULTIPLEXER
  //is a divider actually there? An unconnected input repeats the previous channel (the SIG cap holds it),
  //so read it after two different channels: a real divider reads the same both times.
  static int scansSinceCheck = SUPPLY_REFERENCE_SETTLE_SCANS;
  if (++scansSinceCheck >= SUPPLY_REFERENCE_SETTLE_SCANS){
    scansSinceCheck = 0;
    analogPinRead(MUX(0));
    analogPinRead(PIN_SUPPLY_REFERENCE); delayMicroseconds(SUPPLY_REFERENCE_SETTLE_US);
    supplyReferenceCheck[0] = analogPinRead(PIN_SUPPLY_REFERENCE);
    analogPinRead(MUX(14));
    analogPinRead(PIN_SUPPLY_REFERENCE); delayMicroseconds(SUPPLY_REFERENCE_SETTLE_US);
    supplyReferenceCheck[1] = analogPinRead(PIN_SUPPLY_REFERENCE);
    bool connected = abs(supplyReferenceCheck[0] - supplyReferenceCheck[1]) < 40;
    if (connected && !supplyReferenceConnected) supplyReferenceNormal = 0; //start the normal level fresh
    supplyReferenceConnected = connected;
  }
  //the divider (~5k source) charging the SIG cap settles slower than a sensor: select, wait, then average
  analogPinRead(PIN_SUPPLY_REFERENCE);
  delayMicroseconds(SUPPLY_REFERENCE_SETTLE_US);
  long sum = 0;
  for (int i = 0; i < SUPPLY_REFERENCE_READS; i++) sum += analogPinRead(PIN_SUPPLY_REFERENCE);
  supplyReferenceNow = (float)sum / SUPPLY_REFERENCE_READS;
  //the normal level follows slowly (dips last ~10-20 ms, this averages over ~1 s)
  if (supplyReferenceNormal <= 0) supplyReferenceNormal = supplyReferenceNow;
  else supplyReferenceNormal += (supplyReferenceNow - supplyReferenceNormal) / SUPPLY_REFERENCE_SETTLE_SCANS;
  //off, or nothing sensible on the reference input (no divider fitted): no correction
  bool plausible = supplyReferenceNow > ANALOG_MAX / 8 && supplyReferenceNow < ANALOG_MAX - ANALOG_MAX / 16;
  supplyCorrection = (supplyReferenceEnabled && supplyReferenceConnected && plausible) ? supplyReferenceNormal / supplyReferenceNow : 1.0f;
  if (supplyCorrection < 0.8f || supplyCorrection > 1.25f) supplyCorrection = 1.0f; //wild = something's wrong, don't amplify it
  #endif
}

int medianOfFive(const int* values){
  int sorted[5];
  for (int i = 0; i < 5; i++) sorted[i] = values[i];
  for (int i = 1; i < 5; i++)
    for (int j = i; j > 0 && sorted[j - 1] > sorted[j]; j--){ int swap = sorted[j]; sorted[j] = sorted[j - 1]; sorted[j - 1] = swap; }
  return sorted[2];
}

long mapWide(long x, long inMin, long inMax, long outMin, long outMax){
  return (long)(((int64_t)(x - inMin) * (int64_t)(outMax - outMin)) / (int64_t)(inMax - inMin)) + outMin;
}

void getFingerPositions(bool calibrating, bool reset){
  updateSupplyCorrection();
  #if FLEXION_MIXING == MIXING_NONE //no mixing, just linear
  int rawFingersFlexion[NUM_FINGERS] = {NO_THUMB?0:analogPinRead(PIN_THUMB), analogPinRead(PIN_INDEX), analogPinRead(PIN_MIDDLE), analogPinRead(PIN_RING), analogPinRead(PIN_PINKY)};
  
  #elif FLEXION_MIXING == MIXING_SINCOS
  int rawFingersFlexion[NUM_FINGERS] = {NO_THUMB?0:sinCosMix(PIN_THUMB, PIN_THUMB_SECOND, 0 ), 
                                  sinCosMix(PIN_INDEX, PIN_INDEX_SECOND, 1 ), 
                                  sinCosMix(PIN_MIDDLE,PIN_MIDDLE_SECOND,2 ), 
                                  sinCosMix(PIN_RING,  PIN_RING_SECOND,  3 ), 
                                  sinCosMix(PIN_PINKY, PIN_PINKY_SECOND, 4 )};

  #endif

  int rawFingers[2 * NUM_FINGERS];


  //DEBUG: re-comment these lines and re-enable comm->output() in _main.ino when done troubleshooting
  /*
  Serial.print(rawFingersFlexion[0]);
  Serial.print(",");
  Serial.print(rawFingersFlexion[1]);
  Serial.print(",");
  Serial.print(rawFingersFlexion[2]);
  Serial.print(",");
  Serial.print(rawFingersFlexion[3]);
  Serial.print(",");
  Serial.println(rawFingersFlexion[4]);
  */


  #if USING_SPLAY
    int rawFingersSplay[NUM_FINGERS] = {NO_THUMB?0:corrected(analogPinRead(PIN_THUMB_SPLAY)), 
                              corrected(analogPinRead(PIN_INDEX_SPLAY)), 
                              corrected(analogPinRead(PIN_MIDDLE_SPLAY)), 
                              corrected(analogPinRead(PIN_RING_SPLAY)), 
                              corrected(analogPinRead(PIN_PINKY_SPLAY))};
  #else
    int rawFingersSplay[NUM_FINGERS] = {0,0,0,0,0};
  #endif

  //raw mode: hand the readings to the main loop (sin/cos are captured in sinCosMix)
  static int splayHistoryIndex = 0;
  splayHistoryIndex = (splayHistoryIndex + 1) % 5;
  for (int i = 0; i < NUM_FINGERS; i++){
    lastSplayRaw[i] = rawFingersSplay[i];
    splayHistory[i][splayHistoryIndex] = rawFingersSplay[i];
    lastSplayFiltered[i] = medianOfFive(splayHistory[i]);
    #if FLEXION_MIXING == MIXING_NONE
    lastSinRaw[i] = rawFingersFlexion[i];
    lastCosRaw[i] = 0;
    #endif
  }
    //memcpy(rawFingers, rawFingersFlexion, 5); //memcpy doesn't seem to work here
    //memcpy(&rawFingers[5], rawFingersSplay, 5); 

  for (int i = 0; i < NUM_FINGERS; i++){
    rawFingers[i] = rawFingersFlexion[i];
    rawFingers[i+NUM_FINGERS] = rawFingersSplay[i];
  }
  
  
  //flip pot values if needed, per-finger since hand-wired sensors can differ finger to finger
  for (int i = 0; i < NUM_FINGERS; i++){
    if (FLIP_FLEXION_PER_FINGER[i])
      rawFingers[i] = ANALOG_MAX - rawFingers[i];
  }

  for (int i = NUM_FINGERS; i < 2 * NUM_FINGERS; i++){
    if (FLIP_SPLAY_PER_FINGER[i - NUM_FINGERS])
      rawFingers[i] = ANALOG_MAX - rawFingers[i];
  }
  
  #if ENABLE_MEDIAN_FILTER
  for (int i = 0; i < 2 * NUM_FINGERS; i++){
    rmSamples[i].add( rawFingers[i] );
    rawFingers[i] = rmSamples[i].getMedian();
  }
  #endif

  //reset max and mins as needed
  if (reset){
    for (int i = 0; i <2 * NUM_FINGERS; i++){
      #if FLEXION_MIXING == MIXING_SINCOS
      if (i < NUM_FINGERS){
        totalOffset1[i] = 0;
        previousAngleValid[i] = false;
      }
      #endif
      maxFingers[i] = INT_MIN;
      minFingers[i] = INT_MAX;
    }
  }
  
  //if during the calibration sequence, make sure to update max and mins
  if (calibrating){
    for (int i = 0; i < 2*NUM_FINGERS; i++){
      if (rawFingers[i] > maxFingers[i])
        #if CLAMP_SENSORS
          maxFingers[i] = ( rawFingers[i] <= CLAMP_MAX )? rawFingers[i] : CLAMP_MAX;
        #else
          maxFingers[i] = rawFingers[i];
          if (savedTravel && (maxFingers[i] - minFingers[i] > maxTravel[i]))
              minFingers[i] = maxFingers[i] - maxTravel[i];
        #endif
      if (rawFingers[i] < minFingers[i])
        #if CLAMP_SENSORS
          minFingers[i] = ( rawFingers[i] >= CLAMP_MIN )? rawFingers[i] : CLAMP_MIN;
        #else
          minFingers[i] = rawFingers[i];
          if (savedTravel && (maxFingers[i] - minFingers[i] > maxTravel[i]))
              maxFingers[i] = minFingers[i] + maxTravel[i];
        #endif
    }
  }

  //rest-pose capture: for flexion, tap always overwrites the min (open/0) bound with the current
  //reading, leaving whatever max (closed) was set by the long-hold calibration untouched.
  //For splay (side-to-side), there's no open/closed direction - tap instead sets the neutral
  //center point that left/right deflection gets measured from.
  if (restPoseCaptureRequested){
    //with app calibration a tap re-zeros the turn counting (hand open)
    for (int i = 0; i < NUM_FINGERS; i++) hostZeroPending[i] = true;
    for (int i = 0; i < NUM_FINGERS; i++){
      if (maxFingers[i] == INT_MIN)
        continue; //no long-calibrate has set a max for this channel yet, nothing sane to anchor against
      minFingers[i] = rawFingers[i];
    }
    for (int i = NUM_FINGERS; i < 2*NUM_FINGERS; i++){
      splayCenter[i - NUM_FINGERS] = rawFingers[i];
      splayCenterSet[i - NUM_FINGERS] = true;
    }
    restPoseCaptureRequested = false;
  }

  for (int i = 0; i < 2*NUM_FINGERS; i++){
  if (i == target){
    targetFlexionMin = minFingers[i];
    targetFlexionMax = maxFingers[i];
    targetFlexionCurrent = rawFingers[i];
    targetMaxTravel = maxTravel[i];
  }

    bool isSplayWithCenter = (i >= NUM_FINGERS) && splayCenterSet[i - NUM_FINGERS];

    if (isSplayWithCenter){
      //splay: independent scaling each side of center, so left/right deflection don't have to
      //match - center maps to ANALOG_MAX/2, full deflection either way maps to 0 or ANALOG_MAX.
      int center = splayCenter[i - NUM_FINGERS];
      if (rawFingers[i] >= center && maxFingers[i] != center)
        fingerPos[i] = ANALOG_MAX/2 + mapWide(rawFingers[i], center, maxFingers[i], 0, ANALOG_MAX/2);
      else if (rawFingers[i] < center && minFingers[i] != center)
        fingerPos[i] = ANALOG_MAX/2 + mapWide(rawFingers[i], minFingers[i], center, -(ANALOG_MAX/2), 0);
      else
        fingerPos[i] = ANALOG_MAX/2;
      if (i == target)
        targetProcessed = fingerPos[i];
      #if CLAMP_ANALOG_MAP
        if (fingerPos[i] < 0)
          fingerPos[i] = 0;
        if (fingerPos[i] > ANALOG_MAX)
          fingerPos[i] = ANALOG_MAX;
      #endif
    }
    else if (minFingers[i] != maxFingers[i]){
      fingerPos[i] = mapWide( rawFingers[i], minFingers[i], maxFingers[i], 0, ANALOG_MAX );
      if (i == target)
        targetProcessed = fingerPos[i];
      #if CLAMP_ANALOG_MAP
        if (fingerPos[i] < 0)
          fingerPos[i] = 0;
        if (fingerPos[i] > ANALOG_MAX)
          fingerPos[i] = ANALOG_MAX;
      #endif
    }
    else {
      fingerPos[i] = ANALOG_MAX / 2;
    }

  }

  //app calibration overrides (when the helper has pushed one)
  for (int i = 0; i < NUM_FINGERS; i++){
    int position = hostCurlPosition(i);
    if (position >= 0) fingerPos[i] = position;
    position = hostSplayPosition(i);
    if (position >= 0) fingerPos[NUM_FINGERS + i] = position;
  }

  //(pressing the calibrate button used to force every finger to 0 while held - a visible drop in VR,
  //and the button is pressed for pose calibration. Removed: the fingers keep reporting.)
  #if DEBUG_PRINT_TARGET
  Serial.print(target);
  Serial.print(" ");
  Serial.print(targetSinMin);
  Serial.print(" ");
  Serial.print(targetSinMax);
  Serial.print(" ");
  Serial.print(targetSinCurrent);
  Serial.print(" ");
  Serial.print(targetCosMin);
  Serial.print(" ");
  Serial.print(targetCosMax);
  Serial.print(" ");
  Serial.print(targetCosCurrent);
  Serial.print(" ");
  Serial.print(targetFlexionMin);
  Serial.print(" ");
  Serial.print(targetFlexionMax);
  Serial.print(" ");
  Serial.print(targetFlexionCurrent);
  Serial.print(" ");
  Serial.print(targetMaxTravel);
  Serial.print(" ");
  Serial.print(targetProcessed);

  Serial.println();
  Serial.flush();
  #endif
}

int analogReadDeadzone(int pin){
  int raw = analogPinRead(pin);
  if (abs(ANALOG_MAX/2 - raw) < JOYSTICK_DEADZONE * ANALOG_MAX / 100)
    return ANALOG_MAX/2;
  else
    return raw;
}

int getJoyX(){
  #if JOYSTICK_BLANK
  return ANALOG_MAX/2;
  #elif JOY_FLIP_X
  return ANALOG_MAX - analogReadDeadzone(PIN_JOY_X);
  #else
  return analogReadDeadzone(PIN_JOY_X);
  #endif
}

int getJoyY(){
  #if JOYSTICK_BLANK
  return ANALOG_MAX/2;
  #elif JOY_FLIP_Y
  return ANALOG_MAX - analogReadDeadzone(PIN_JOY_Y);
  #else
  return analogReadDeadzone(PIN_JOY_Y);
  #endif
}

bool getButton(byte pin){
  return digitalRead(pin) != HIGH;
}

#if FLEXION_MIXING == MIXING_SINCOS
//mixing
int sinCosMix(int sinPin, int cosPin, int i){

  int sinRaw = corrected(analogPinRead(sinPin));
  int cosRaw = corrected(analogPinRead(cosPin));
  lastSinRaw[i] = sinRaw; //for raw mode, before any filtering
  lastCosRaw[i] = cosRaw;

  #if INTERFILTER_MODE != INTERFILTER_NONE
    sinSamples[i].add(sinRaw);
    cosSamples[i].add(cosRaw);
    int sinCalib = sinSamples[i].getMedian();
    int cosCalib = cosSamples[i].getMedian();
    lastSinFiltered[i] = sinCalib; //for ZNoise f
    lastCosFiltered[i] = cosCalib;
    #if INTERFILTER_MODE == INTERFILTER_ALL
      sinRaw = sinCalib;
      cosRaw = cosCalib;
    #endif
  #else
    int sinCalib = sinRaw;
    int cosCalib = cosRaw;
  #endif 

  if (!savedInter){
    //scaling
    sinMin[i] = min(sinCalib, sinMin[i]);
    sinMax[i] = max(sinCalib, sinMax[i]);

    cosMin[i] = min(cosCalib, cosMin[i]);
    cosMax[i] = max(cosCalib, cosMax[i]);
  }

  if (i==target){
    targetSinMin = sinMin[i];
    targetSinMax = sinMax[i];
    targetSinCurrent = sinRaw;
    targetCosMin = cosMin[i];
    targetCosMax = cosMax[i];
    targetCosCurrent = cosRaw;
  }

  int sinScaled = map(sinRaw, sinMin[i], sinMax[i], -ANALOG_MAX, ANALOG_MAX);
  int cosScaled = map(cosRaw, cosMin[i], cosMax[i], -ANALOG_MAX, ANALOG_MAX);


  //trigonometry stuffs
  double angleRaw = atan2(sinScaled, cosScaled);

  //with a known sensor circle (ZCircle / saved), a reading far off it is an electrical glitch, not rotation:
  //don't let it move the turn counter (a blip that crosses the wrap point would otherwise cost a whole turn)
  bool offCircle = false;
  if (savedInter){
    double radius = sqrt((double)sinScaled * sinScaled + (double)cosScaled * cosScaled) / ANALOG_MAX;
    offCircle = radius < 0.7 || radius > 1.3;
  }

  //unwrap: compare to the previous sample's angle. A real rotation can't move more than half a
  //turn (PI) between samples at this loop rate, so any jump that big means we crossed the wrap
  //point - the direction comes from the sign of the jump itself, not a static heuristic, so
  //back-and-forth motion can't accumulate a directional bias the old sinScaled>cosScaled check did.
  if (offCircle && previousAngleValid[i]){
    angleRaw = previousAngle[i]; //hold the last good angle
  }
  else if (previousAngleValid[i]){
    double delta = angleRaw - previousAngle[i];
    if (delta > PI)
      totalOffset1[i]--;
    else if (delta < -PI)
      totalOffset1[i]++;
  }
  previousAngle[i] = angleRaw;
  previousAngleValid[i] = true;
  double totalAngle = angleRaw + 2*PI * totalOffset1[i];
  lastTotalCentiTurns[i] = (int)(totalAngle / (2*PI) * 100); //for raw mode
  lastTotalAngle[i] = totalAngle; //for app calibration
  lastCircleRadius[i] = sqrt((double)sinScaled * sinScaled + (double)cosScaled * cosScaled) / ANALOG_MAX;
  

  return (int)(totalAngle * ANALOG_MAX);
  
}
#endif

//host-supplied sensor circle (the helper fits it properly, min/max learning gets the centre wrong when a
//finger covers less than a full turn). Stops range learning so the turn counter uses this from now on.
bool setSensorRange(int finger, int newSinMin, int newSinMax, int newCosMin, int newCosMax){
  #if FLEXION_MIXING == MIXING_SINCOS
  if (finger < 0 || finger >= NUM_FINGERS || newSinMax <= newSinMin || newCosMax <= newCosMin) return false;
  sinMin[finger] = newSinMin;
  sinMax[finger] = newSinMax;
  cosMin[finger] = newCosMin;
  cosMax[finger] = newCosMax;
  hostCal.sinMin[finger] = newSinMin; //kept for ZSaveCal
  hostCal.sinMax[finger] = newSinMax;
  hostCal.cosMin[finger] = newCosMin;
  hostCal.cosMax[finger] = newCosMax;
  savedInter = true;                   //stop learning ranges (same flag a saved calibration uses)
  previousAngleValid[finger] = false;  //the angle shifts with the new centre - don't count that as rotation
  return true;
  #else
  return false;
  #endif
}

//finger position 0..ANALOG_MAX from the app calibration, or -1 if this finger has none
int hostCurlPosition(int i){
  #if FLEXION_MIXING == MIXING_SINCOS
  int mode = hostCal.curlMode[i];
  if (mode == HOSTCAL_OFF) return -1;
  float span = hostCal.curlClosed[i] - hostCal.curlOpen[i];
  if (fabs(span) < 0.0001f) return -1;

  double turns;
  if (lastCircleRadius[i] < 0.7f || lastCircleRadius[i] > 1.3f){
    //off the sensor circle: an electrical glitch, not a rotation - hold the last good value
    if (!lastHostTurnsValid[i]) return -1;
    turns = lastHostTurns[i];
  }
  else if (mode == HOSTCAL_GAP){
    double fromGap = fmod(lastTotalAngle[i] - hostCal.wrapAngle[i], 2*PI);
    if (fromGap < 0) fromGap += 2*PI;
    turns = fromGap / (2*PI);
    //a real finger can't move half a turn in one loop: a jump that big is a reading slipping across the gap
    if (lastHostTurnsValid[i] && fabs(turns - lastHostTurns[i]) > 0.5) turns = lastHostTurns[i];
  }
  else {
    double total = lastTotalAngle[i] / (2*PI);
    if (hostZeroPending[i]){
      //open hand now: pick the whole turn that puts this reading nearest the open point
      hostZeroTurns[i] = (int)lround(total - hostCal.curlOpen[i]);
      hostZeroPending[i] = false;
    }
    turns = total - hostZeroTurns[i];
  }

  lastHostTurns[i] = turns;
  lastHostTurnsValid[i] = true;
  long position = (long)((turns - hostCal.curlOpen[i]) / span * ANALOG_MAX);
  if (position < 0) position = 0;
  if (position > ANALOG_MAX) position = ANALOG_MAX;
  return (int)position;
  #else
  return -1;
  #endif
}

//splay 0..ANALOG_MAX (centre = ANALOG_MAX/2) from the app calibration, or -1 if none
int hostSplayPosition(int i){
  if (!hostCal.splaySet[i]) return -1;
  int value = lastSplayFiltered[i], center = hostCal.splayCenter[i]; //same 5-scan median raw mode sends
  long position;
  if (value >= center && hostCal.splayMax[i] > center)
    position = ANALOG_MAX/2 + mapWide(value, center, hostCal.splayMax[i], 0, ANALOG_MAX/2);
  else if (value < center && center > hostCal.splayMin[i])
    position = ANALOG_MAX/2 + mapWide(value, hostCal.splayMin[i], center, -(ANALOG_MAX/2), 0);
  else
    position = ANALOG_MAX/2;
  if (position < 0) position = 0;
  if (position > ANALOG_MAX) position = ANALOG_MAX;
  return (int)position;
}

void saveHostCalibration(){
  prefs.putBytes("hostcal", (byte*)&hostCal, sizeof(hostCal));
}

void clearHostCalibration(){
  memset(&hostCal, 0, sizeof(hostCal));
  prefs.remove("hostcal");
  for (int i = 0; i < NUM_FINGERS; i++) lastHostTurnsValid[i] = false;
}

//boot: restore a saved app calibration (circles first, so the turn counter uses them straight away)
void loadHostCalibration(){
  if (prefs.getBytesLength("hostcal") != sizeof(hostCal)) return;
  prefs.getBytes("hostcal", &hostCal, sizeof(hostCal));
  for (int i = 0; i < NUM_FINGERS; i++){
    if (hostCal.sinMax[i] > hostCal.sinMin[i] && hostCal.cosMax[i] > hostCal.cosMin[i])
      setSensorRange(i, hostCal.sinMin[i], hostCal.sinMax[i], hostCal.cosMin[i], hostCal.cosMax[i]);
  }
}

int hostCalibratedFingers(){
  int count = 0;
  for (int i = 0; i < NUM_FINGERS; i++) if (hostCal.curlMode[i] != HOSTCAL_OFF) count++;
  return count;
}

void saveTravel()
{
  prefs.putBytes("maxTravel", (byte*)(&maxTravel), sizeof(maxTravel));

  /*byte flags = EEPROM.read(0x00);
  flags |= 0x01;  // Set bit 0
  EEPROM.write(0x00, flags); // Save clamping saved limits flag

  int addr = 0x01;  // Start address for flexion and splay values

  for (int i = 0; i < 2*NUM_FINGERS; i++) {
    int diff = maxFingers[i] - minFingers[i]; // Calculate the difference
    EEPROM.put(addr, diff); // Store the difference into the EEPROM at the current address
    addr += sizeof(int); // Increment the address by 4 because we're storing int values
  }
  
  EEPROM.commit(); // Ensure changes are written to EEPROM

  loadTravel();*/
}

void saveIntermediate()
{
  #if FLEXION_MIXING == MIXING_SINCOS //sensor ranges only exist with sin/cos sensors (pots: nothing to save)
  prefs.putBytes("sinMax", (byte*)(&sinMax), sizeof(sinMax));
  prefs.putBytes("sinMin", (byte*)(&sinMin), sizeof(sinMin));
  prefs.putBytes("cosMax", (byte*)(&cosMax), sizeof(cosMax));
  prefs.putBytes("cosMin", (byte*)(&cosMin), sizeof(cosMin));
  #endif

  /*byte flags = EEPROM.read(0x00);
  flags |= 0x02;  // Set bit 1
  EEPROM.write(0x00, flags); // Save intermediate values saved flag

  int address = 0x29; // Start address for sin and cos values

  for(int i = 0; i < NUM_FINGERS; i++)
  {
    EEPROM.put(address, sinMax[i]);
    address += sizeof(int);
    EEPROM.put(address, sinMin[i]);
    address += sizeof(int);
    EEPROM.put(address, cosMax[i]);
    address += sizeof(int);
    EEPROM.put(address, cosMin[i]);
    address += sizeof(int);
  }
  
  EEPROM.commit(); // Ensure changes are written to EEPROM*/
}

void clearFlags()
{
  prefs.clear();

  /*EEPROM.write(0x00, 0x00); // Clear the flags
  EEPROM.commit(); // Ensure the changes are written to EEPROM*/
}

bool isSavedLimits()
{
  return (prefs.getBytesLength("maxTravel") != 0);

  /*byte flags = EEPROM.read(0x00);
  return flags & 0x01;  // Check bit 0 */
}

bool isSavedIntermediate()
{
  return (prefs.getBytesLength("sinMax") > 0 && prefs.getBytesLength("sinMin") > 0 && prefs.getBytesLength("cosMax") > 0 && prefs.getBytesLength("cosMin") > 0);

  /*byte flags = EEPROM.read(0x00);
  return flags & 0x02;  // Check bit 1*/
}

void loadTravel()
{
  if(prefs.getBytesLength("maxTravel") == 0)
    return; // If clamping saved limits is not stored, do nothing
  prefs.getBytes("maxTravel", &maxTravel, sizeof(maxTravel));

  /*byte flags = EEPROM.read(0x00);
  if (!(flags & 0x01)) return; // If clamping saved limits flag is not set, do nothing

  int addr = 0x01;  // Start address for flexion and splay values

  for (int i = 0; i < 2*NUM_FINGERS; i++) {
    EEPROM.get(addr, maxTravel[i]); // Load the max travel value from the EEPROM at the current address
    addr += sizeof(int); // Increment the address by 4 because we're storing int values
  }*/
}

void loadIntermediate()
{
  #if FLEXION_MIXING == MIXING_SINCOS
  if(!isSavedIntermediate())
    return; // no saved sensor ranges
  prefs.getBytes("sinMax", &sinMax, sizeof(sinMax));
  prefs.getBytes("sinMin", &sinMin, sizeof(sinMin));
  prefs.getBytes("cosMax", &cosMax, sizeof(cosMax));
  prefs.getBytes("cosMin", &cosMin, sizeof(cosMin));
  #endif

  /*byte flags = EEPROM.read(0x00);
  if (!(flags & 0x02)) return; // If intermediate values saved flag is not set, do nothing

  int address = 0x29; // Start address for sin and cos values

  for(int i = 0; i < NUM_FINGERS; i++)
  {
    EEPROM.get(address, sinMax[i]);
    address += sizeof(int);

    EEPROM.get(address, sinMin[i]);
    address += sizeof(int);

    EEPROM.get(address, cosMax[i]);
    address += sizeof(int);

    EEPROM.get(address, cosMin[i]);
    address += sizeof(int);
  }*/
}


